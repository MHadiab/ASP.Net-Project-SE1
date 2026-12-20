using System.Diagnostics;
using Prometheus;

namespace Ledger_and_Inventory_Service.Monitoring;

public static class RedMetrics
{
    private static readonly Histogram Duration = Metrics.CreateHistogram(
        "http_request_duration_seconds", "Time spent handling matched HTTP API requests.",
        new HistogramConfiguration
        {
            LabelNames = ["method", "route", "status"],
            Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.15, 0.2, 0.25, 0.5, 1, 2, 5, 10, 30, 60]
        });

    public static void Install(WebApplication app)
    {
        // Only enabled in the isolated local monitoring stack.
        app.MapMetrics("/metrics").AllowAnonymous();
        app.Use(async (context, next) =>
        {
            var pattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            if (pattern is null || !context.Request.Path.StartsWithSegments("/api"))
            {
                await next(context);
                return;
            }

            var route = "/" + pattern.TrimStart('/');
            var method = context.Request.Method.ToUpperInvariant();
            var start = Stopwatch.GetTimestamp();
            var status = 500;
            try
            {
                await next(context);
                status = context.Response.StatusCode;
            }
            finally
            {
                Duration.WithLabels(method, route, status.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Observe(Stopwatch.GetElapsedTime(start).TotalSeconds);
            }
        });
    }
}
