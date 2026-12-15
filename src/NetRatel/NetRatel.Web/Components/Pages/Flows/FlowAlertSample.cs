using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Web.Components.Pages.Flows;

internal static class FlowAlertSample
{
    internal static FlowEventDataDto Sensor(DateTimeOffset occurredAt)
    {
        var sensor = Guid.Parse("88888888-8888-4888-8888-888888888888");
        var condition = Guid.Parse("99999999-9999-4999-8999-999999999999");
        return new(Guid.Empty, sensor, "Sample API availability", "Server", "sensor:" + condition.ToString("N"),
            nameof(MonitoringMetricKind.SyntheticSensor), "Critical", null, null, occurredAt)
        {
            Sensor = new(new(sensor, condition, new(SensorSourceKind.Server)), SensorKind.Http, "Sample API",
                "Expected HTTP 200", "Server", new(Guid.NewGuid(), occurredAt, SensorOutcome.Down,
                    SensorFailure.UnexpectedStatus, new(TotalMilliseconds: 125, HttpStatus: 503), 3))
        };
    }
}
