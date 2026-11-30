using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Inbound;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;

namespace CassiniFlow.Application.UseCases;

/// <summary>
/// Application use case orchestrating planetary observatory hardware automation:
/// closed-loop mount feature tracking, V-Curve autofocus, L-R-G-B filter sequences, and lunar/solar mosaics.
/// </summary>
public sealed class ObservatoryAutomationUseCase : IObservatoryAutomationUseCase
{
    private readonly IMountDriver _mountDriver;
    private readonly IFocuserDriver _focuserDriver;
    private readonly IFilterWheelDriver _filterWheelDriver;
    private readonly ILiveStackingUseCase _liveStacking;
    private DateTimeOffset _lastFeatureTrackingPulseUtc = DateTimeOffset.MinValue;

    public ObservatoryAutomationUseCase(
        IMountDriver mountDriver,
        IFocuserDriver focuserDriver,
        IFilterWheelDriver filterWheelDriver,
        ILiveStackingUseCase liveStacking)
    {
        _mountDriver = mountDriver ?? throw new ArgumentNullException(nameof(mountDriver));
        _focuserDriver = focuserDriver ?? throw new ArgumentNullException(nameof(focuserDriver));
        _filterWheelDriver = filterWheelDriver ?? throw new ArgumentNullException(nameof(filterWheelDriver));
        _liveStacking = liveStacking ?? throw new ArgumentNullException(nameof(liveStacking));
    }

    public Task<IReadOnlyList<MountDescriptor>> DiscoverMountsAsync(bool includeSimulated, CancellationToken cancellationToken = default)
        => _mountDriver.DiscoverAsync(includeSimulated, cancellationToken);

    public Task<MountStatus> ConnectMountAsync(string mountId, CancellationToken cancellationToken = default)
        => _mountDriver.ConnectAsync(mountId, cancellationToken);

    public Task DisconnectMountAsync(CancellationToken cancellationToken = default)
        => _mountDriver.DisconnectAsync(cancellationToken);

    public Task<MountStatus> GetMountStatusAsync(CancellationToken cancellationToken = default)
        => _mountDriver.GetStatusAsync(cancellationToken);

    public async Task<FeatureTrackingPulse?> ProcessFeatureTrackingShiftAsync(
        double shiftX,
        double shiftY,
        FeatureTrackingConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.IsEnabled)
        {
            return null;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        int minIntervalMs = Math.Clamp(config.MinIntervalMs, 50, 10000);
        if ((now - _lastFeatureTrackingPulseUtc).TotalMilliseconds < minIntervalMs)
        {
            return null;
        }

        MountStatus status = await _mountDriver.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.IsConnected || status.IsSlewing || status.IsPulseGuiding)
        {
            return null;
        }

        FeatureTrackingPulse? pulse = FeatureTrackingController.ComputePulse(shiftX, shiftY, config);
        if (pulse is null)
        {
            return null;
        }

        _lastFeatureTrackingPulseUtc = now;

        if (pulse.RaDirection is GuideDirection raDir && pulse.RaDurationMs > 0)
        {
            await _mountDriver.PulseGuideAsync(raDir, pulse.RaDurationMs, cancellationToken).ConfigureAwait(false);
        }

        if (pulse.DecDirection is GuideDirection decDir && pulse.DecDurationMs > 0)
        {
            await _mountDriver.PulseGuideAsync(decDir, pulse.DecDurationMs, cancellationToken).ConfigureAwait(false);
        }

        return pulse;
    }

    public Task PulseGuideAsync(GuideDirection direction, int durationMs, CancellationToken cancellationToken = default)
        => _mountDriver.PulseGuideAsync(direction, durationMs, cancellationToken);

    public Task SlewMountAsync(double raHours, double decDegrees, CancellationToken cancellationToken = default)
        => _mountDriver.SlewToAsync(raHours, decDegrees, cancellationToken);

    public Task<IReadOnlyList<FocuserDescriptor>> DiscoverFocusersAsync(bool includeSimulated, CancellationToken cancellationToken = default)
        => _focuserDriver.DiscoverAsync(includeSimulated, cancellationToken);

    public Task<FocuserStatus> ConnectFocuserAsync(string focuserId, CancellationToken cancellationToken = default)
        => _focuserDriver.ConnectAsync(focuserId, cancellationToken);

    public Task DisconnectFocuserAsync(CancellationToken cancellationToken = default)
        => _focuserDriver.DisconnectAsync(cancellationToken);

    public Task<FocuserStatus> GetFocuserStatusAsync(CancellationToken cancellationToken = default)
        => _focuserDriver.GetStatusAsync(cancellationToken);

    public async Task<FocuserStatus> MoveFocuserToAsync(int targetPosition, CancellationToken cancellationToken = default)
    {
        await _focuserDriver.MoveToAsync(targetPosition, cancellationToken).ConfigureAwait(false);
        return await _focuserDriver.GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AutofocusResult> RunAutofocusVCurveAsync(
        AutofocusConfig config,
        Func<CancellationToken, Task<double>> sampleFocusScoreAsync,
        IProgress<AutofocusSample>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(sampleFocusScoreAsync);

        FocuserStatus initial = await _focuserDriver.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!initial.IsConnected)
        {
            return new AutofocusResult(false, 0, 0, 0, Array.Empty<AutofocusSample>(), "Focuser is not connected.");
        }

        int stepCount = Math.Clamp(config.StepCount, 3, 25);
        int halfRange = Math.Clamp(config.StepRange, 20, 10000);
        int startPos = Math.Clamp(initial.Position - halfRange, 0, initial.MaxStep);
        int endPos = Math.Clamp(initial.Position + halfRange, 0, initial.MaxStep);
        if (endPos <= startPos)
        {
            endPos = Math.Min(initial.MaxStep, startPos + stepCount);
        }

        int settleMs = Math.Clamp(config.SettleMs, 0, 5000);
        int samplesPerStep = Math.Clamp(config.SamplesPerStep, 1, 10);
        var samples = new List<AutofocusSample>(stepCount);

        for (int i = 0; i < stepCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double t = stepCount == 1 ? 0.5 : (double)i / (stepCount - 1);
            int targetPos = (int)Math.Round(startPos + t * (endPos - startPos));

            await _focuserDriver.MoveToAsync(targetPos, cancellationToken).ConfigureAwait(false);
            if (settleMs > 0)
            {
                await Task.Delay(settleMs, cancellationToken).ConfigureAwait(false);
            }

            double sumScore = 0.0;
            for (int s = 0; s < samplesPerStep; s++)
            {
                sumScore += await sampleFocusScoreAsync(cancellationToken).ConfigureAwait(false);
            }

            double avgScore = sumScore / samplesPerStep;
            var sample = new AutofocusSample(targetPos, avgScore);
            samples.Add(sample);
            progress?.Report(sample);
        }

        (int bestPos, double predictedScore, double rSquared) = AutofocusVCurveFitter.FitBestFocus(samples);
        await _focuserDriver.MoveToAsync(bestPos, cancellationToken).ConfigureAwait(false);

        return new AutofocusResult(
            true,
            bestPos,
            predictedScore,
            rSquared,
            samples,
            $"Autofocus converged at step {bestPos} (R²={rSquared:F2}).");
    }

    public Task<IReadOnlyList<FilterWheelDescriptor>> DiscoverFilterWheelsAsync(bool includeSimulated, CancellationToken cancellationToken = default)
        => _filterWheelDriver.DiscoverAsync(includeSimulated, cancellationToken);

    public Task<FilterWheelStatus> ConnectFilterWheelAsync(string wheelId, CancellationToken cancellationToken = default)
        => _filterWheelDriver.ConnectAsync(wheelId, cancellationToken);

    public Task DisconnectFilterWheelAsync(CancellationToken cancellationToken = default)
        => _filterWheelDriver.DisconnectAsync(cancellationToken);

    public Task<FilterWheelStatus> GetFilterWheelStatusAsync(CancellationToken cancellationToken = default)
        => _filterWheelDriver.GetStatusAsync(cancellationToken);

    public async Task<FilterWheelStatus> SelectFilterSlotAsync(int slotIndex, CancellationToken cancellationToken = default)
    {
        await _filterWheelDriver.SelectSlotAsync(slotIndex, cancellationToken).ConfigureAwait(false);
        return await _filterWheelDriver.GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> RunPlanetarySequenceAsync(
        IReadOnlyList<PlanetarySequenceStep> steps,
        SerCaptureOptions baseCaptureOptions,
        IProgress<PlanetarySequenceProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(baseCaptureOptions);

        var recordedFiles = new List<string>();
        if (steps.Count == 0)
        {
            return recordedFiles;
        }

        FilterWheelStatus wheelStatus = await _filterWheelDriver.GetStatusAsync(cancellationToken).ConfigureAwait(false);

        for (int i = 0; i < steps.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PlanetarySequenceStep step = steps[i];

            if (wheelStatus.IsConnected)
            {
                await _filterWheelDriver.SelectSlotAsync(step.FilterSlot, cancellationToken).ConfigureAwait(false);
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }

            string cleanFilter = string.IsNullOrWhiteSpace(step.FilterName) ? $"F{step.FilterSlot + 1}" : step.FilterName.Trim();
            int repeats = Math.Clamp(step.RepeatCount, 1, 50);
            int durationSec = Math.Clamp(step.DurationSeconds, 1, 3600);

            progress?.Report(new PlanetarySequenceProgress(
                IsRunning: true,
                CurrentStepIndex: i + 1,
                TotalSteps: steps.Count,
                CurrentFilterName: cleanFilter,
                CurrentRepeat: 1,
                TotalRepeats: repeats,
                StatusMessage: $"Capturing {cleanFilter} ({durationSec}s x{repeats})...",
                RecordedFiles: recordedFiles.ToArray()));

            SerCaptureOptions stepOptions = baseCaptureOptions.Clone();
            stepOptions.LimitMode = SerCaptureLimitMode.TimeLimited;
            stepOptions.DurationSeconds = durationSec;
            stepOptions.SequenceCount = repeats;
            stepOptions.FilePrefix = $"{baseCaptureOptions.FilePrefix}_{cleanFilter}";
            stepOptions.WinJuposTargetName = string.IsNullOrWhiteSpace(baseCaptureOptions.WinJuposTargetName)
                ? cleanFilter
                : $"{baseCaptureOptions.WinJuposTargetName}_{cleanFilter}";

            IReadOnlyList<string> files = await _liveStacking.StartAdvancedSerRecordingAsync(stepOptions, cancellationToken).ConfigureAwait(false);
            recordedFiles.AddRange(files);
        }

        progress?.Report(new PlanetarySequenceProgress(
            IsRunning: false,
            CurrentStepIndex: steps.Count,
            TotalSteps: steps.Count,
            CurrentFilterName: string.Empty,
            CurrentRepeat: 0,
            TotalRepeats: 0,
            StatusMessage: $"Sequence complete ({recordedFiles.Count} files).",
            RecordedFiles: recordedFiles.ToArray()));

        return recordedFiles;
    }

    public IReadOnlyList<MosaicPanel> BuildMosaicGrid(MosaicGridConfig config)
        => MosaicGridPlanner.BuildGrid(config);

    public async Task<MountStatus> SlewToMosaicPanelAsync(MosaicPanel panel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(panel);
        await _mountDriver.SlewToAsync(panel.RaHours, panel.DecDegrees, cancellationToken).ConfigureAwait(false);
        return await _mountDriver.GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }
}
