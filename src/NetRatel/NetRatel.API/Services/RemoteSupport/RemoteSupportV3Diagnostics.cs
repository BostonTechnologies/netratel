using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace NetRatel.API.Services.RemoteSupport;

internal static class RemoteSupportV3Diagnostics
{
    private static readonly Meter Meter = new("NetRatel");

    public static readonly Histogram<double> WindowsStage = Meter.CreateHistogram<double>("netratel.remote_support.v3.windows_stage_elapsed", "ms");
    public static readonly Histogram<double> WindowsDuration = Meter.CreateHistogram<double>("netratel.remote_support.v3.windows_duration", "s");
    public static readonly ActivitySource Activity = new("NetRatel");
    public static readonly UpDownCounter<long> ActiveViews = Meter.CreateUpDownCounter<long>("netratel.remote_support.v3.active_views");
    public static readonly Counter<long> Lifecycle = Meter.CreateCounter<long>("netratel.remote_support.v3.lifecycle");
    public static readonly Histogram<double> CaptureRoundTrip = Meter.CreateHistogram<double>("netratel.remote_support.v3.capture_roundtrip", "ms");
    public static readonly Histogram<double> RenderRoundTrip = Meter.CreateHistogram<double>("netratel.remote_support.v3.render_roundtrip", "ms");
    public static readonly Counter<long> AbandonedFrames = Meter.CreateCounter<long>("netratel.remote_support.v3.abandoned_frames");
    public static readonly Counter<long> DuplicateFrames = Meter.CreateCounter<long>("netratel.remote_support.v3.duplicate_frames");
    public static readonly Histogram<double> FirstRender = Meter.CreateHistogram<double>("netratel.remote_support.v3.first_render", "ms");
    public static readonly Counter<long> InputPauses = Meter.CreateCounter<long>("netratel.remote_support.v3.input_pauses");
    public static readonly Counter<long> InputActivations = Meter.CreateCounter<long>("netratel.remote_support.v3.input_activations");
    public static readonly Histogram<double> InputRoundTrip = Meter.CreateHistogram<double>("netratel.remote_support.v3.input_roundtrip", "ms");
    public static readonly UpDownCounter<long> ActiveReplicaForwards = Meter.CreateUpDownCounter<long>("netratel.remote_support.v3.active_replica_forwards");
    public static readonly Counter<long> Admission = Meter.CreateCounter<long>("netratel.remote_support.v3.admission");
    public static readonly Counter<long> InputOutcomes = Meter.CreateCounter<long>("netratel.remote_support.v3.input_outcomes");
    public static readonly Counter<long> RenderCredits = Meter.CreateCounter<long>("netratel.remote_support.v3.render_credits");
    public static readonly Counter<long> RouteChanges = Meter.CreateCounter<long>("netratel.remote_support.v3.route_changes");
}
