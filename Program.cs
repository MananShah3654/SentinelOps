using Microsoft.EntityFrameworkCore;
using SentinelOps.Data;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var connection = builder.Configuration
    .GetConnectionString("SentinelOpsDb")
    ?? throw new InvalidOperationException(
        "Missing SentinelOpsDb connection.");

builder.Services.AddDbContext<SentinelOpsDbContext>(
    options => options.UseSqlServer(
        connection,
        sql => sql.EnableRetryOnFailure()));

var blobUri = builder.Configuration["BlobStorage:ServiceUri"]
?? throw new InvalidOperationException("Missing BlobStorage:ServiceUri");

var container = builder.Configuration["BlobStorage:ContainerName"]
?? throw new InvalidOperationException("Missing BlobStorage:ContainerName");

TokenCredential storageCredential = builder.Environment.IsDevelopment()
? new AzureCliCredential()
: new ManagedIdentityCredential();

builder.Services.AddSingleton(
new BlobServiceClient(new Uri(blobUri), storageCredential)
.GetBlobContainerClient(container));

var app = builder.Build();

// Configure the HTTP request pipeline.
// Swagger is enabled in every environment so the deployed API can be tried from the browser.
app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "SentinelOps CI/CD v1");
    options.RoutePrefix = string.Empty; // Swagger UI opens at the root URL
});

if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseAuthorization();

app.MapControllers();

app.MapGet("/health/live", () =>
    Results.Ok(new { status = "alive" }));

app.Run();
