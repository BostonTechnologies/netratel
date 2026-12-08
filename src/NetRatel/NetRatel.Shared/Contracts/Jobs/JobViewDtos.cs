using System.Text.Json.Serialization;
using NetRatel.Shared.Contracts.Secrets;

namespace NetRatel.Shared.Contracts.Jobs;

public sealed record JobViewDto(JobDto Job, bool CanManage, IReadOnlyList<JobViewStepDto> Steps,
    IReadOnlyList<JobParamDto> Inputs, IReadOnlyList<JobTargetNode> Nodes, int TargetCount,
    string? GroupName, string? TargetStatus, ExecutionIdentityMode? RunAsMode);

public sealed record JobViewStepDto(int Ordinal, JobStepTypeDto Type, bool Enabled, string? Runner,
    string? SourceName, string? SourceRuntime, bool? SharedSource);

public sealed record JobRunStatsDto(DateTimeOffset FromUtc, DateTimeOffset ToUtc, int ExecutionCount, int Succeeded,
    int Failed, int Cancelled, int TimedOut, int Unknown, int InFlight, double? AverageCompletedSeconds,
    JobRunStatsLastExecutionDto? Last, IReadOnlyList<JobRunStatsBucketDto> Buckets);

public sealed record JobRunStatsLastExecutionDto(
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] ulong Id,
    DateTimeOffset CreatedAtUtc, JobRunStatusDto Status);

public sealed record JobRunStatsBucketDto(DateTimeOffset FromUtc, int Succeeded, int Unsuccessful);
