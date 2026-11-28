using System.Globalization;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Web.Services.Jobs;

namespace NetRatel.Web.Components.Pages.Jobs;

public partial class JobEditDialog
{
    private const string DailySchedule = "daily";
    private const string WeekdaySchedule = "weekdays";
    private static readonly string[] FixedSchedulePresets =
    [
        JobSchedulePresets.Every30Seconds, JobSchedulePresets.EveryMinute, JobSchedulePresets.Every5Minutes,
        JobSchedulePresets.Every15Minutes, JobSchedulePresets.Every30Minutes, JobSchedulePresets.Hourly
    ];
    private static readonly DayOfWeek[] ScheduleDays =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    ];
    private static readonly string[] ScheduleZones = TimeZoneInfo.GetSystemTimeZones()
        .Select(zone => zone.Id).Append("UTC").Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();

    private JobScheduleDto? _savedSchedule;
    private bool _scheduleEnabled;
    private bool _scheduleCronMode;
    private bool _scheduleDirty;
    private bool _reauthorizeSchedule;
    private string _scheduleTimeZoneId = "Africa/Johannesburg";
    private string _schedulePreset = DailySchedule;
    private string _scheduleExpression = "0 8 * * *";
    private TimeSpan? _scheduleTime = TimeSpan.FromHours(8);
    private HashSet<DayOfWeek> _selectedScheduleDays = ScheduleDays.ToHashSet();
    private CancellationTokenSource? _schedulePreviewCancellation;
    private JobSchedulePreviewDto? _schedulePreview;
    private string? _scheduleError;

    private void ApplySchedule(JobScheduleDto? schedule)
    {
        _savedSchedule = schedule;
        _scheduleEnabled = schedule?.Enabled == true;
        _scheduleTimeZoneId = schedule?.TimeZoneId ?? "Africa/Johannesburg";
        _scheduleTime = TimeSpan.TryParse(schedule?.TimeOfDay, CultureInfo.InvariantCulture, out var time)
            ? time : TimeSpan.FromHours(8);
        _selectedScheduleDays = schedule?.DaysOfWeek?.Select(day => Enum.Parse<DayOfWeek>(day, true)).ToHashSet()
            ?? ScheduleDays.ToHashSet();
        _scheduleExpression = schedule?.CronExpression ?? MakeDailyExpression() ?? "";
        _schedulePreset = RecognizePreset(_scheduleExpression);
        _scheduleCronMode = _schedulePreset.Length == 0;
        _scheduleDirty = false;
    }

    private string RecognizePreset(string expression)
    {
        if (FixedSchedulePresets.Contains(expression, StringComparer.Ordinal)) return expression;
        if (expression != MakeDailyExpression()) return "";
        return _selectedScheduleDays.Count == 7 ? DailySchedule : WeekdaySchedule;
    }

    private string? MakeDailyExpression()
    {
        if (_scheduleTime is not { } time || _selectedScheduleDays.Count == 0) return null;
        var days = _selectedScheduleDays.Count == 7 ? "*" : string.Join(",", _selectedScheduleDays.Select(day => (int)day).Order());
        return FormattableString.Invariant($"{time.Minutes} {time.Hours} * * {days}");
    }

    private JobScheduleDto? ScheduleDraft()
    {
        if (!_scheduleEnabled) return _savedSchedule is not null || _scheduleDirty ? new(false) : null;
        if (!_scheduleCronMode && _schedulePreset is DailySchedule or WeekdaySchedule)
        {
            var expression = MakeDailyExpression();
            if (expression is not null) return new(true, _scheduleTimeZoneId, CronExpression: expression);
            return new(true, _scheduleTimeZoneId, _scheduleTime?.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
                _selectedScheduleDays.Select(day => day.ToString()).ToArray());
        }
        return new(true, _scheduleTimeZoneId, CronExpression: _scheduleExpression);
    }

    private Task SetScheduleEnabled(bool enabled)
    {
        _scheduleEnabled = enabled;
        if (!enabled) _reauthorizeSchedule = false;
        return ScheduleEditedAsync();
    }

    private void SetScheduleMode(bool custom)
    {
        var current = ScheduleDraft()?.CronExpression;
        _scheduleExpression = current ?? _scheduleExpression;
        _scheduleCronMode = custom;
        if (!custom) _schedulePreset = RecognizePreset(_scheduleExpression);
    }

    private Task SetSchedulePreset(string preset)
    {
        _schedulePreset = preset;
        if (preset == DailySchedule) _selectedScheduleDays = ScheduleDays.ToHashSet();
        else if (preset == WeekdaySchedule && _selectedScheduleDays.Count == 7)
            _selectedScheduleDays = ScheduleDays.Take(5).ToHashSet();
        else if (FixedSchedulePresets.Contains(preset, StringComparer.Ordinal))
            _scheduleExpression = preset;
        return ScheduleEditedAsync();
    }

    private Task SetScheduleDay(DayOfWeek day, bool selected)
    {
        if (selected) _selectedScheduleDays.Add(day);
        else _selectedScheduleDays.Remove(day);
        return ScheduleEditedAsync();
    }

    private Task OnScheduleTimeChanged(TimeSpan? time)
    {
        _scheduleTime = time;
        return ScheduleEditedAsync();
    }

    private Task SetScheduleExpression(string? expression)
    {
        _scheduleExpression = expression ?? "";
        return ScheduleEditedAsync();
    }

    private Task SetScheduleZone(string? zone)
    {
        if (string.IsNullOrWhiteSpace(zone)) return Task.CompletedTask;
        _scheduleTimeZoneId = zone;
        return ScheduleEditedAsync();
    }

    private static Task<IEnumerable<string>> SearchScheduleZones(string? query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ScheduleZones.Where(zone => string.IsNullOrWhiteSpace(query) ||
            zone.Contains(query.Trim().Replace(' ', '_'), StringComparison.OrdinalIgnoreCase)).Take(16));
    }

    private Task ScheduleEditedAsync()
    {
        _scheduleDirty = true;
        return RefreshSchedulePreviewAsync();
    }

    private async Task RefreshSchedulePreviewAsync(bool debounce = true)
    {
        _schedulePreviewCancellation?.Cancel();
        _schedulePreview = null;
        _scheduleError = null;
        if (!_scheduleEnabled || ScheduleDraft() is not { } draft || _selectedTenant is not { } tenant) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _schedulePreviewCancellation = request;
        try
        {
            if (debounce) await Task.Delay(TimeSpan.FromMilliseconds(250), request.Token);
            var preview = await JobApi.PreviewScheduleAsync(new(draft, tenant.Id), request.Token);
            if (ReferenceEquals(_schedulePreviewCancellation, request) && !request.IsCancellationRequested)
                _schedulePreview = preview;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            if (!ReferenceEquals(_schedulePreviewCancellation, request) || request.IsCancellationRequested) return;
            _scheduleError = error is JobScheduleApiException ? error.Message : "The schedule preview is unavailable.";
        }
        finally
        {
            if (ReferenceEquals(_schedulePreviewCancellation, request)) _schedulePreviewCancellation = null;
        }
    }

    private async Task ActivateScheduleAsync()
    {
        if (_jobId is not { } id || _savedSchedule is not { Activation: JobScheduleActivation.PendingActivation } saved ||
            _scheduleDirty || DefinitionSnapshot != _savedDefinition || _isSaving) return;

        _isSaving = true;
        try
        {
            ApplySchedule(await JobApi.ActivateScheduleAsync(id, new(saved.Revision, _reauthorizeSchedule), _disposeCts.Token));
            _reauthorizeSchedule = false;
            _savedDefinition = DefinitionSnapshot;
            await RefreshSchedulePreviewAsync(debounce: false);
        }
        catch (Exception error)
        {
            _scheduleError = error.Message;
        }
        finally
        {
            _isSaving = false;
        }
    }

    private static string ScheduleStateLabel(JobScheduleActivation activation) => activation switch
    {
        JobScheduleActivation.Active => "Active",
        JobScheduleActivation.PendingActivation => "Pending activation",
        _ => "Disabled"
    };
}
