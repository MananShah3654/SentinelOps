# Azure SQL + EF Core: Step-by-Step Guide (SentinelOps)

What you end up with: an ASP.NET Core (.NET 10) API that stores `Incident` rows in an Azure SQL Database, with the table created by an EF Core migration, and deployed to Azure App Service.

```
Swagger / client ──HTTP──> App Service (API) ──SQL (port 1433)──> Azure SQL Database
                                  ▲
                      connection string lives in App Service settings (Azure)
                      or user-secrets (your PC) — never in git
```

---

## Part 1 — Create the database in Azure

### 1.1 Create the SQL server + database
1. Portal → search **SQL databases** → **Create**.
2. **Resource group:** create new, e.g. `rg-sentinelops`.
3. **Database name:** `sentinelops-sql-db`.
4. **Server:** *Create new*
   - Server name: globally unique, e.g. `sql-sentinelops-<yourname>` (becomes `<name>.database.windows.net`)
   - Location: same region as your App Service (less latency, no cross-region cost)
   - Authentication: **SQL authentication** → set an admin login and a **strong** password. Save it in a password manager.
5. **Workload / compute:** pick *Development* or **Serverless** (or Basic DTU) — cheapest for learning. Serverless can auto-pause, so the first request after idle is slow.
6. **Review + create** → **Create**.

*Why a "server" and a "database"?* The logical SQL server holds the login and firewall; the database holds your tables. One server can hold many databases.

### 1.2 Open the firewall (very common stumbling block)
Azure SQL rejects everyone by default (error **40615**).
1. Open the **SQL server** resource (not the database). From the database page, click the *Server name* link on Overview.
2. Left menu → **Security → Networking**.
3. **Public access:** *Selected networks*.
4. **Firewall rules → Add your client IPv4 address** → **Save**.
5. Tick **Allow Azure services and resources to access this server** → **Save**. (Lets App Service reach the DB.)

> Home ISPs rotate IPs. If the error comes back, run `Invoke-RestMethod https://api.ipify.org` to see your current IP and add it.

### 1.3 Copy the connection string
Database → **Connection strings** → **ADO.NET (SQL authentication)**. Replace `{your_password}`:

```
Server=tcp:<server>.database.windows.net,1433;Initial Catalog=<db>;Persist Security Info=False;User ID=<admin>;Password=<password>;MultipleActiveResultSets=False;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;
```

---

## Part 2 — Wire the API to the database

### 2.1 Install packages
```powershell
dotnet add package Microsoft.EntityFrameworkCore.SqlServer --version 10.0.14
dotnet add package Microsoft.EntityFrameworkCore.Design    --version 10.0.14
```
*SqlServer* is the provider (also used for Azure SQL). *Design* is needed only for migrations tooling. Keep EF package versions **equal** to the `dotnet-ef` tool version (next step).

### 2.2 Install the EF command-line tool (matching version!)
```powershell
dotnet tool install --global dotnet-ef --version 10.0.14
dotnet ef --version
```
A mismatch (e.g. tool 11.x with EF 10.x) caused the confusing error *"Format of the initialization string does not conform to specification starting at index 0"*.

### 2.3 Model — `Models/Incident.cs`
```csharp
using System.ComponentModel.DataAnnotations;
namespace SentinelOps.Models;

public class Incident
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required(AllowEmptyStrings = false)]
    public string ServiceName { get; set; } = "";

    [Required(AllowEmptyStrings = false)]
    public string ErrorMessage { get; set; } = "";

    [AllowedValues("Low", "Medium", "High", "Critical")]
    public string Severity { get; set; } = "High";

    public string Status { get; set; } = "Open";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
```
`Id` as `Guid` becomes the primary key by convention (property named `Id`).

### 2.4 DbContext — `Data/SentinelOpsDbContext.cs`
```csharp
using Microsoft.EntityFrameworkCore;
using SentinelOps.Models;
namespace SentinelOps.Data;

public class SentinelOpsDbContext(DbContextOptions<SentinelOpsDbContext> options)
    : DbContext(options)
{
    public DbSet<Incident> Incidents => Set<Incident>();
}
```
Each `DbSet<T>` = one table. `Incidents` → table `Incidents`.

### 2.5 Register it — `Program.cs`
```csharp
using Microsoft.EntityFrameworkCore;
using SentinelOps.Data;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();

var connection = builder.Configuration.GetConnectionString("SentinelOpsDb")
    ?? throw new InvalidOperationException("Missing SentinelOpsDb connection.");

builder.Services.AddDbContext<SentinelOpsDbContext>(options =>
    options.UseSqlServer(connection, sql => sql.EnableRetryOnFailure()));
```
- The name `"SentinelOpsDb"` must match your config key exactly.
- `EnableRetryOnFailure()` retries transient Azure SQL hiccups (serverless wake-up, brief failovers).

### 2.6 Controller — `Controllers/IncidentsController.cs`
```csharp
[ApiController]
[Route("api/[controller]")]
public class IncidentsController(SentinelOpsDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> GetIncidents(CancellationToken ct)
    {
        var incidents = await db.Incidents
            .AsNoTracking()                       // read-only = faster
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        return Ok(incidents);
    }

    [HttpPost]
    public async Task<IActionResult> CreateIncident(Incident incident, CancellationToken ct)
    {
        incident.Id = Guid.NewGuid();             // never trust client-set values
        incident.CreatedAt = DateTime.UtcNow;
        incident.Status = "Open";

        db.Incidents.Add(incident);
        await db.SaveChangesAsync(ct);
        return StatusCode(201, incident);
    }
}
```
The `(SentinelOpsDbContext db)` constructor parameter is dependency injection; the name `db` is what the methods use. `[ApiController]` auto-returns `400` when validation attributes fail.

---

## Part 3 — Store the connection string locally (never commit it)

```powershell
dotnet user-secrets init
dotnet user-secrets set "ConnectionStrings:SentinelOpsDb" "Server=tcp:...;Password=...;"
dotnet user-secrets list
```
- Secrets live in `%APPDATA%\Microsoft\UserSecrets\<id>\secrets.json`, outside the repo.
- They load **only in the Development environment**. `dotnet ef` and `dotnet run` use Development by default.
- Do **not** put the password in `appsettings.json` (it gets committed).

Quick check that EF can see it (read-only):
```powershell
dotnet ef dbcontext info
```
It should print `Database name` and `Data source`.

---

## Part 4 — Create the table with a migration

A **migration** is C# code describing a schema change. EF turns it into SQL.

```powershell
# 1. Generate the migration (creates Migrations/ folder)
dotnet ef migrations add InitialCreate

# 2. (Optional) see the pending state - needs firewall access
dotnet ef migrations list

# 3. Apply it to Azure SQL
dotnet ef database update
```
Success ends with `Done.` EF creates two things:
- `Incidents` table
- `__EFMigrationsHistory` table (EF's record of applied migrations)

**Prefer a SQL file** (to review or run in the portal Query editor)?
```powershell
dotnet ef migrations script --idempotent -o Migrations/InitialCreate.sql
```

**Changing the model later** (e.g. add a property):
```powershell
dotnet ef migrations add AddAssignedTo
dotnet ef database update
```
Never edit an already-applied migration; add a new one. To undo an *unapplied* one: `dotnet ef migrations remove`.

---

## Part 5 — Verify in Azure

1. Database → **Query editor (preview)** → log in with the SQL admin.
2. Run:
   ```sql
   SELECT * FROM Incidents;
   SELECT * FROM __EFMigrationsHistory;
   ```
3. Run locally and test:
   ```powershell
   dotnet run
   ```
   In Swagger: `POST /api/incidents`
   ```json
   { "serviceName": "Payments", "errorMessage": "DB timeout", "severity": "Critical" }
   ```
   Expect `201`. Then `GET /api/incidents` and the `SELECT` above should show the row.

---

## Part 6 — Create the App Service (the web host for your API)

### 6.1 Create it
1. Portal → **Create a resource → Web App** (or search **App Services → Create → Web App**).
2. **Basics**
   - Subscription / **Resource group:** use the same one as the database (`rg-sentinelops`).
   - **Name:** globally unique, e.g. `sentinelops-api-<yourname>` → URL `https://<name>.azurewebsites.net`.
   - **Publish:** Code
   - **Runtime stack:** **.NET 10 (LTS)** — must match `<TargetFramework>net10.0</TargetFramework>` in the csproj.
   - **Operating System:** Linux (cheaper) or Windows — either works.
   - **Region:** same as the SQL server.
   - **Pricing plan:** *Free F1* or *Basic B1* for learning. (Free has quotas and no "Always on".)
3. **Deployment tab → Continuous deployment: Enable**, choose your GitHub account, org, repo `SentinelOps`, branch `main`. Azure then creates the GitHub Actions workflow file for you and stores the credentials as repo secrets. (If you skip this, use Part 6.4.)
4. **Review + create → Create**.

### 6.2 Add the connection string (the key step)
1. App Service → **Settings → Environment variables** → tab **Connection strings** → **Add**.
2. Fill in:
   - **Name:** `SentinelOpsDb` — must match `GetConnectionString("SentinelOpsDb")` exactly (case-sensitive).
   - **Value:** the full string from Part 1.3, no quotes around it.
   - **Type:** **SQLAzure**
   - **Deployment slot setting:** leave unticked (only for staging slots).
3. Click **OK**, then **Apply** at the bottom of the page and confirm the restart. *The setting is not saved until you click Apply.*

At runtime Azure exposes it as the environment variable `SQLAZURECONNSTR_SentinelOpsDb`, and ASP.NET Core maps it back so `GetConnectionString("SentinelOpsDb")` just works — no code change.

### 6.3 Other App Service settings
- **Settings → Configuration → General settings:** turn **HTTPS Only** *On*. (Redirects http → https at the Azure front end; that's why `Program.cs` only calls `UseHttpsRedirection()` in Development.)
- **Always on:** On (Basic tier and above) so the app doesn't idle out.
- **Environment:** Azure sets `ASPNETCORE_ENVIRONMENT=Production` by default. That's why local **user-secrets are not used in Azure** — the connection string comes from the setting above. Only add an `ASPNETCORE_ENVIRONMENT` app setting if you deliberately want a different value.
- SQL server → **Networking** → tick **Allow Azure services and resources to access this server** (Part 1.2). Without this, the app gets a 500 on every database call.

### 6.4 Deployment with GitHub Actions
If you enabled Continuous deployment in 6.1, the workflow already exists in `.github/workflows/`. To set it up later:
1. App Service → **Deployment → Deployment Center**.
2. Source: **GitHub** → authorize → pick org / repo / branch `main`.
3. Azure commits a workflow `.yml` to your repo and adds the publish credentials as GitHub secrets (or use **Manage publish profile** → download → add as secret `AZUREAPPSERVICE_PUBLISHPROFILE_...`).
4. The workflow roughly does: `dotnet restore` → `dotnet build` → `dotnet publish` → upload artifact → deploy to the Web App.

Make sure the workflow's `dotnet-version` is `10.0.x`.

```powershell
git add .
git commit -m "Describe your change"
git push        # triggers the deploy
```
Watch progress at GitHub → repo → **Actions**.

### 6.5 Verify the live app
1. Open `https://<name>.azurewebsites.net/` (Swagger opens at the root in this project).
2. `POST /api/incidents` → `201`, then `GET /api/incidents` → your row.
3. In Azure **Query editor**: `SELECT * FROM Incidents;`.
4. If something fails: App Service → **Monitoring → Log stream** shows live errors; **Diagnose and solve problems** gives guided checks.

The migration is applied **once** from your PC (Part 4). Deployments do **not** change the schema. After adding a new migration locally, run `dotnet ef database update` again against Azure before (or right after) deploying code that needs it.

---

## Part 7 — Cost control and cleanup

- Everything lives in one resource group, so deleting the group removes the web app, plan, SQL server and database together: **Resource groups → rg-sentinelops → Delete resource group**.
- Cheapest options: App Service **Free F1**; SQL **Serverless** with auto-pause, or **Basic** DTU.
- Check spend at **Cost Management + Billing → Cost analysis**. Consider a **Budget** alert.
- Stop (not delete) the web app with **Stop** on its Overview page when not using it. A SQL database keeps billing for storage even when paused.

---

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `Error 40615 ... IP address ... not allowed` | Firewall | Add your current IP (Part 1.2); wait ~2 min |
| `Format of the initialization string ... index 0` | `dotnet-ef` version ≠ EF version, or bad `--connection` text | Install matching tool (2.2); don't pass placeholder `--connection` |
| `Missing SentinelOpsDb connection` | Secret / app setting missing or misnamed | `dotnet user-secrets list`; check App Service connection string name |
| `Login failed for user` | Wrong user/password | Re-copy the string; passwords with `;` need quoting: `Password='a;b'` |
| `name 'db' does not exist` | DbContext not injected | Constructor `(SentinelOpsDbContext db)` + `using` lines (2.6) |
| `The name 'X' is used by an existing migration` | Migration already created | Skip `add`; run `database update`, or `migrations remove` first |
| App 500 only in Azure | Firewall "Allow Azure services" off, or wrong setting type | Parts 6.2 and 6.3; check **Log stream** |
| First request very slow | Serverless DB auto-paused | Normal; retry, or disable auto-pause |

---

## Security checklist
- Never commit passwords; use user-secrets locally and App Service settings in Azure.
- Rotate the SQL admin password if it was ever pasted into chat or a screenshot (SQL server → **Reset password**), then update both places.
- Delete any `0.0.0.0–255.255.255.255` firewall rule once you're done testing.
- For production, prefer **Microsoft Entra / managed identity** over SQL passwords, and give the app a least-privilege DB user instead of the admin.
