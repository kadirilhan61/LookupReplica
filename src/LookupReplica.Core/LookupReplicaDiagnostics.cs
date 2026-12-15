namespace LookupReplica;

/// <summary>
/// Names of the <see cref="System.Diagnostics.Metrics.Meter"/> and
/// <see cref="System.Diagnostics.ActivitySource"/> that LookupReplica writes telemetry to.
/// Use them with OpenTelemetry, for example <c>metrics.AddMeter(LookupReplicaDiagnostics.MeterName)</c>
/// and <c>tracing.AddSource(LookupReplicaDiagnostics.ActivitySourceName)</c>.
/// </summary>
public static class LookupReplicaDiagnostics
{
    /// <summary>The name of the meter that carries LookupReplica metrics.</summary>
    public const string MeterName = "LookupReplica";

    /// <summary>The name of the activity source that carries LookupReplica traces.</summary>
    public const string ActivitySourceName = "LookupReplica";
}
