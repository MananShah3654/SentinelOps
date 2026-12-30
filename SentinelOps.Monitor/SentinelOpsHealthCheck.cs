using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SentinelOps.Monitor;

public sealed class SentinelOpsHealthCheck
{
    private static readonly HttpClient Client =
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

    private readonly IConfiguration _config;
    private readonly ILogger<SentinelOpsHealthCheck> _log;

    public SentinelOpsHealthCheck(
        IConfiguration config,
        ILogger<SentinelOpsHealthCheck> log)
    {
        _config = config;
        _log = log;
    }

    [Function("SentinelOpsHealthCheck")]
    public async Task Run(
        [TimerTrigger("%HealthCheckSchedule%")] TimerInfo timer,
        CancellationToken cancellationToken)
    {
        var address = _config["HealthCheckUrl"];

        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttp &&
             url.Scheme != Uri.UriSchemeHttps))
        {
            _log.LogError("Set HealthCheckUrl to a valid HTTP or HTTPS URL.");
            return;
        }

        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await Client.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            var status = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                _log.LogInformation(
                    "Probe healthy: HTTP {Status} in {ElapsedMs} ms. Past due: {PastDue}",
                    status, stopwatch.ElapsedMilliseconds, timer.IsPastDue);
            }
            else
            {
                _log.LogWarning(
                    "Probe failed: HTTP {Status} in {ElapsedMs} ms.",
                    status, stopwatch.ElapsedMilliseconds);
            }
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            _log.LogWarning(
                "Probe timed out after {ElapsedMs} ms.",
                stopwatch.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning(
                "Probe could not reach API: {ErrorType}.",
                ex.GetType().Name);
        }
    }
}