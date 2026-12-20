using System;
using System.Linq;
using BIG.Unity.Diagnostics;
using UnityEngine;

namespace BIG.Unity.Networking.DevTools
{
    /// <summary>
    /// Frame rate over the last few seconds, the way players feel it: the current rate, the average, the <b>1% low</b>
    /// (average of the slowest 1% of frames — stutter shows here long before it moves the average) and the single worst
    /// frame. Real (unscaled) frame times, sampled every frame also while the module is collapsed or the overlay hidden,
    /// so opening it shows what just happened. CPU / GPU split when the platform reports it (Player Settings > Frame
    /// Timing Stats).
    /// <para> Capture finds out WHY it is slow: <see cref="PerformanceCapture"/>. </para>
    /// </summary>
    internal sealed class PerformancePanel : DevPanel
    {
        private const float WINDOW = 5f;          // Seconds of history the statistics cover.
        private const float NOW_WINDOW = 0.5f;    // "Current" rate: the last half second (a per-frame number is unreadable).
        private const float STATS_INTERVAL = 0.25f;
        private const int CAPACITY = 4096;        // Frames kept: 5 s at up to ~800 FPS.
        private const int TOP_COSTS = 6;          // Capture results shown here; the report file has all of them.

        private readonly float[] _frameTimes = new float[CAPACITY]; // Ring buffer, seconds.
        private readonly float[] _sorted = new float[CAPACITY];
        private readonly FrameTiming[] _timings = new FrameTiming[1];
        private int _next, _count;

        private float _statsAt = -1f;
        private float _fpsNow, _fpsAverage, _fpsLow, _averageMs, _worstMs;
        private double _cpuMs, _gpuMs;

        public override string Title => "Performance";
        public override int Order => -10; // First: the one number you look for.
        public override string Badge { get { Compute(); return $"{_fpsNow:0} FPS"; } }
        public override string BadgeStyle { get { Compute(); return Rate(_fpsNow); } }

        public override void Tick()
        {
            float frame = Time.unscaledDeltaTime;
            if (frame <= 0f) return;
            _frameTimes[_next] = frame;
            _next = (_next + 1) % CAPACITY;
            if (_count < CAPACITY) _count++;

            FrameTimingManager.CaptureFrameTimings();
        }

        public override void Build(DevUI ui)
        {
            ui.Text(() => { Compute(); return $"{_fpsNow:0} FPS  ·  {_averageMs:0.0} ms"; }, () => Rate(_fpsNow));
            ui.Text(() => $"avg {_fpsAverage:0}  ·  1% low {_fpsLow:0}  ·  worst frame {_worstMs:0.0} ms   (last {WINDOW:0} s)",
                () => Rate(_fpsLow));
            ui.Section(() => _cpuMs > 0d || _gpuMs > 0d)
                .Text(() => $"CPU {_cpuMs:0.0} ms  ·  GPU {(_gpuMs > 0d ? _gpuMs.ToString("0.0") + " ms" : "n/a")}", () => DevUI.MUTED);
            ui.Text(() =>
            {
                var resolution = Screen.currentResolution;
                string cap = QualitySettings.vSyncCount > 0 ? $"vsync {QualitySettings.vSyncCount}"
                    : Application.targetFrameRate > 0 ? $"cap {Application.targetFrameRate}" : "uncapped";
                return $"{Screen.width}×{Screen.height}  ·  display {resolution.refreshRateRatio.value:0} Hz  ·  {cap}";
            }, () => DevUI.MUTED);
            ui.Button("Reset", () => { _count = 0; _next = 0; _statsAt = -1f; });
            BuildCapture(ui);
        }

        private static void BuildCapture(DevUI ui)
        {
            ui.Heading("Why is it slow?");
            ui.Button(() => PerformanceCapture.Current == null ? "Capture — stand still for about a minute" : "Cancel capture", () =>
            {
                if (PerformanceCapture.Current == null) PerformanceCapture.Run();
                else PerformanceCapture.Current.Cancel();
            });

            var running = ui.Section(() => PerformanceCapture.Current != null);
            running.Bar(() => PerformanceCapture.Current != null ? PerformanceCapture.Current.Progress : 0f);
            running.Text(() => PerformanceCapture.Current != null
                ? $"{PerformanceCapture.Current.Status}  ·  ~{PerformanceCapture.Current.SecondsLeft:0} s left" : "", () => DevUI.MUTED);

            var result = ui.Section(() => PerformanceCapture.Current == null && PerformanceCapture.LastReport != null);
            result.Text(() => PerformanceCapture.LastReport?.Verdict ?? "", () => DevUI.WARN);
            result.List(() => PerformanceCapture.LastReport?.Warnings ?? Enumerable.Empty<string>(), warning => warning,
                (row, warning) => row.Text(warning, DevUI.BAD));
            result.List(() => PerformanceCapture.LastReport?.Ranking.Take(TOP_COSTS) ?? Enumerable.Empty<ExperimentResult>(),
                cost => $"{cost.Experiment.Name}{cost.SavedMs}", // With the number: a new capture rebuilds the rows.
                (row, cost) => row.Text($"−{cost.SavedMs:0.0} ms  ·  {cost.Experiment.Name}"),
                "Nothing tested makes a measurable difference.");
            var buttons = result.Row();
            buttons.Button("Copy report", () => GUIUtility.systemCopyBuffer = PerformanceCapture.LastReport.ToText());
            buttons.Button("Open folder", () => Application.OpenURL(new Uri(PerformanceCapture.Folder).AbsoluteUri));
        }

        /// <summary> Green from 55, amber from 30, red below. </summary>
        private static string Rate(float fps) => fps >= 55f ? DevUI.GOOD : fps >= 30f ? DevUI.WARN : DevUI.BAD;

        /// <summary> Statistics over the window — a few times per second, however often they are read. </summary>
        private void Compute()
        {
            float now = Time.unscaledTime;
            if (_statsAt >= 0f && now - _statsAt < STATS_INTERVAL) return;
            _statsAt = now;

            // Newest first, until the window is full.
            int frames = 0, nowFrames = 0;
            float total = 0f, nowTotal = 0f, worst = 0f;
            for (int i = 1; i <= _count && total < WINDOW; i++)
            {
                float frame = _frameTimes[(_next - i + CAPACITY) % CAPACITY];
                _sorted[frames++] = frame;
                total += frame;
                if (frame > worst) worst = frame;
                if (nowTotal < NOW_WINDOW)
                {
                    nowTotal += frame;
                    nowFrames++;
                }
            }

            if (frames == 0)
            {
                _fpsNow = _fpsAverage = _fpsLow = _averageMs = _worstMs = 0f;
                return;
            }

            _fpsNow = nowFrames / nowTotal;
            _fpsAverage = frames / total;
            _averageMs = nowTotal / nowFrames * 1000f;
            _worstMs = worst * 1000f;

            // 1% low: the slowest 1% of frames (at least one), as a frame rate.
            Array.Sort(_sorted, 0, frames);
            int slowest = Mathf.Max(1, frames / 100);
            float slowTotal = 0f;
            for (int i = frames - slowest; i < frames; i++) slowTotal += _sorted[i];
            _fpsLow = slowest / slowTotal;

            if (FrameTimingManager.GetLatestTimings(1, _timings) > 0)
            {
                _cpuMs = _timings[0].cpuFrameTime;
                _gpuMs = _timings[0].gpuFrameTime;
            }
        }
    }
}
