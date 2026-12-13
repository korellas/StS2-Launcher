using System;
using Godot;
using STS2Mobile.Diagnostics;
using STS2Mobile.Patches;

namespace STS2Mobile.Launcher.Components;

// Debug performance overlay: four rows of "label · value · sparkline", anchored
// below the status bar in the top-right corner where the game keeps no HUD.
//
// This assembly references GodotSharp directly instead of building through
// Godot.NET.Sdk, so there are no source generators and the engine cannot dispatch
// _Process/_Draw overrides to our types. Everything here therefore runs off the
// SceneTree.ProcessFrame signal and draws with built-in Line2D nodes.
//
// Overhead is deliberately bounded: per-frame work is one timestamp diff, while
// sampling, text formatting and graph updates happen at SampleHz.
public class FpsOverlay : CanvasLayer
{
    private const int SampleHz = 4;
    private const float SampleInterval = 1f / SampleHz;
    private const int HistoryLength = 120; // 30 s at SampleHz
    private const int TopOffset = 84;
    private const int RightMargin = 24;
    private const int GraphWidth = 104;
    private const int RowHeight = 28;
    private const int LabelWidth = 38;
    private const int ValueWidth = 66;
    private const int CaptionSize = 12;
    private const int ValueSize = 16;
    private const int PanelPadding = 6;
    private const int ColumnGap = 6;

    // Keeps a 100% reading off the very top edge, so a full bar still reads as a
    // line rather than merging with the row above.
    private const int GraphInset = 4;

    // Fixed axes: an auto-scaled graph makes 5% GPU look identical to 95%.
    private const float LoadMin = 0f;
    private const float LoadMax = 100f;
    private const float TempMin = 30f;
    private const float TempMax = 60f;
    private const float FpsMin = 0f;
    private const float FpsBaseMax = 60f;

    private const float LoadAlertThreshold = 90f;
    private const float TempAlertThreshold = 50f;

    private static readonly Color PanelColor = new(0.02f, 0.02f, 0.04f, 0.72f);
    private static readonly Color PanelBorder = new(0.55f, 0.55f, 0.62f, 0.28f);
    private static readonly Color TextColor = new(1f, 1f, 1f, 0.92f);
    private static readonly Color AlertLine = new(1f, 0.36f, 0.32f, 0.98f);

    // One hue per metric. A single colour for all four made the rows blur
    // together; these are distinct at a glance but stay within one palette.
    private static readonly Color FpsAccent = new(0.42f, 0.88f, 0.95f, 0.95f);
    private static readonly Color CpuAccent = new(0.98f, 0.78f, 0.36f, 0.95f);
    private static readonly Color GpuAccent = new(0.68f, 0.62f, 0.98f, 0.95f);
    private static readonly Color TempAccent = new(0.98f, 0.58f, 0.35f, 0.95f);

    private static readonly Color CaptionColor = new(0.68f, 0.70f, 0.76f, 0.85f);
    private static readonly Color MidlineColor = new(1f, 1f, 1f, 0.10f);
    private static readonly Color SeparatorColor = new(1f, 1f, 1f, 0.07f);

    private readonly SystemStatsReader _stats = new();

    private StatRow _fpsRow;
    private StatRow _cpuRow;
    private StatRow _gpuRow;
    private StatRow _tempRow;

    private SceneTree _tree;
    private ulong _lastFrameUsec;
    private double _sampleTimer;
    private int _framesSinceSample;

    private static FpsOverlay _instance;

    public static FpsOverlay Show(SceneTree tree)
    {
        Close();
        var overlay = new FpsOverlay { Layer = 128 };
        overlay.ProcessMode = ProcessModeEnum.Always;
        overlay.Build();
        tree.Root.AddChild(overlay);
        overlay.Attach(tree);
        _instance = overlay;
        return overlay;
    }

    public static void Close()
    {
        if (!GodotObject.IsInstanceValid(_instance))
        {
            _instance = null;
            return;
        }
        var overlay = _instance;
        overlay.Detach();
        overlay.Visible = false;
        overlay.QueueFree();
    }

    private static int RowCount() =>
        1
        + (LauncherPatches.OverlayShowCpu ? 1 : 0)
        + (LauncherPatches.OverlayShowGpu ? 1 : 0)
        + (LauncherPatches.OverlayShowTemp ? 1 : 0);

    private void Build()
    {
        int panelWidth = LabelWidth + ValueWidth + GraphWidth + PanelPadding * 2;

        var panel = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 1f,
            AnchorRight = 1f,
            OffsetLeft = -(panelWidth + RightMargin),
            OffsetRight = -RightMargin,
            OffsetTop = TopOffset,
            OffsetBottom = TopOffset + RowHeight * RowCount() + (RowCount() - 1) + PanelPadding * 2,
        };
        var panelStyle = new StyleBoxFlat { BgColor = PanelColor, BorderColor = PanelBorder };
        panelStyle.SetCornerRadiusAll(2);
        panelStyle.SetBorderWidthAll(1);
        panel.AddThemeStyleboxOverride("panel", panelStyle);
        AddChild(panel);

        var rows = new VBoxContainer
        {
            AnchorRight = 1f,
            AnchorBottom = 1f,
            OffsetLeft = PanelPadding,
            OffsetTop = PanelPadding,
            OffsetRight = -PanelPadding,
            OffsetBottom = -PanelPadding,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        rows.AddThemeConstantOverride("separation", 0);
        panel.AddChild(rows);

        // fps is the reason the overlay exists, so it is always present; the rest
        // are switched individually from the launcher.
        _fpsRow = StatRow.Add(rows, "fps", "FPS", FpsMin, FpsBaseMax, FpsAccent, alertAbove: null);

        if (LauncherPatches.OverlayShowCpu)
        {
            AddSeparator(rows);
            _cpuRow = StatRow.Add(
                rows,
                "cpu",
                "CPU",
                LoadMin,
                LoadMax,
                CpuAccent,
                LoadAlertThreshold
            );
        }

        if (LauncherPatches.OverlayShowGpu)
        {
            AddSeparator(rows);
            _gpuRow = StatRow.Add(
                rows,
                "gpu",
                "GPU",
                LoadMin,
                LoadMax,
                GpuAccent,
                LoadAlertThreshold
            );
        }

        if (LauncherPatches.OverlayShowTemp)
        {
            AddSeparator(rows);
            _tempRow = StatRow.Add(
                rows,
                "temp",
                "TEMP",
                TempMin,
                TempMax,
                TempAccent,
                TempAlertThreshold
            );
        }
    }

    private static void AddSeparator(Control parent)
    {
        var line = new ColorRect
        {
            Color = SeparatorColor,
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        parent.AddChild(line);
    }

    private void Attach(SceneTree tree)
    {
        _tree = tree;
        _lastFrameUsec = Time.GetTicksUsec();
        tree.ProcessFrame += OnProcessFrame;
        TreeExiting += Detach;
    }

    private void Detach()
    {
        if (_tree == null)
            return;
        _tree.ProcessFrame -= OnProcessFrame;
        _tree = null;
        if (ReferenceEquals(_instance, this))
            _instance = null;
    }

    private void OnProcessFrame()
    {
        ulong now = Time.GetTicksUsec();
        double delta = (now - _lastFrameUsec) / 1_000_000.0;
        _lastFrameUsec = now;

        if (_tree.Paused || !Visible)
        {
            _sampleTimer = 0;
            _framesSinceSample = 0;
            return;
        }

        _framesSinceSample++;

        _sampleTimer += delta;
        if (_sampleTimer < SampleInterval)
            return;

        Sample(_sampleTimer);
        _sampleTimer = 0;
        _framesSinceSample = 0;
    }

    private void Sample(double elapsed)
    {
        float fps = (float)(_framesSinceSample / elapsed);
        _fpsRow.Push(fps, $"{fps:F0}");

        if (_cpuRow != null)
        {
            float? cpu = _stats.ReadCpuPercent(elapsed);
            _cpuRow.Push(cpu, cpu is float c ? $"{c:F0} %" : null);
        }

        if (_gpuRow != null)
        {
            float? gpu = _stats.ReadGpuPercent();
            _gpuRow.Push(gpu, gpu is float g ? $"{g:F0} %" : null);
        }

        if (_tempRow != null)
        {
            float? temp = _stats.ReadTemperatureCelsius();
            _tempRow.Push(temp, temp is float t ? $"{t:F1} °C" : null);
        }
    }

    // One "label · value · sparkline" line, with its own fixed axis.
    private sealed class StatRow
    {
        private readonly HBoxContainer _container;
        private readonly Label _value;
        private readonly Sparkline _graph;
        private readonly float? _alertAbove;
        private bool _everReadable;
        private bool _alert;
        private string _lastText;

        private StatRow(HBoxContainer container, Label value, Sparkline graph, float? alertAbove)
        {
            _alertAbove = alertAbove;
            _container = container;
            _value = value;
            _graph = graph;
        }

        public static StatRow Add(
            VBoxContainer parent,
            string name,
            string label,
            float min,
            float max,
            Color accent,
            float? alertAbove
        )
        {
            var row = new HBoxContainer
            {
                Name = name,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            row.AddThemeConstantOverride("separation", ColumnGap);
            parent.AddChild(row);

            var caption = MakeLabel(LabelWidth, HorizontalAlignment.Left, CaptionSize);
            caption.Text = label;
            caption.AddThemeColorOverride("font_color", CaptionColor);
            row.AddChild(caption);

            var value = MakeLabel(ValueWidth, HorizontalAlignment.Right, ValueSize);
            row.AddChild(value);

            var graph = new Sparkline(min, max, accent)
            {
                CustomMinimumSize = new Vector2(GraphWidth, RowHeight),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                // Line2D happily paints past its parent's bounds, which let the
                // fps trace spill over the row above and out of the panel.
                ClipContents = true,
            };
            row.AddChild(graph);

            return new StatRow(row, value, graph, alertAbove);
        }

        private static Label MakeLabel(int width, HorizontalAlignment align, int size)
        {
            var label = new Label
            {
                CustomMinimumSize = new Vector2(width, RowHeight),
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
                // Values change width constantly; clipping keeps a long reading
                // from reflowing the row and making the panel jitter.
                ClipText = true,
                AutowrapMode = TextServer.AutowrapMode.Off,
            };
            label.AddThemeColorOverride("font_color", TextColor);
            var mono = GameAssets.Load<Font>(GameAssets.FontMono);
            if (mono != null)
            {
                label.AddThemeFontOverride("font", mono);
                label.AddThemeFontSizeOverride("font_size", size);
            }
            else
            {
                LauncherTheme.ApplyGameFont(label, size, 1f);
            }
            return label;
        }

        // A null sample means the counter was unreadable. Hide the row only while
        // it has never produced a value: once it works, a transient failure keeps
        // the last reading instead of making the row blink in and out.
        public void Push(float? sample, string valueText)
        {
            if (sample is not float v)
            {
                if (!_everReadable)
                    _container.Visible = false;
                return;
            }

            if (!_everReadable)
            {
                _everReadable = true;
                _container.Visible = true;
            }
            if (_lastText != valueText)
            {
                _lastText = valueText;
                _value.Text = valueText;
            }
            bool alert = _alertAbove is float threshold && v >= threshold;
            if (_alert != alert)
            {
                _alert = alert;
                _value.AddThemeColorOverride("font_color", alert ? AlertLine : TextColor);
                _graph.SetAlert(alert);
            }
            _graph.Push(v);
        }
    }

    // Fixed-capacity ring buffer rendered with a built-in Line2D on a fixed axis,
    // so the same shape always means the same load.
    private sealed class Sparkline : Control
    {
        private readonly float[] _samples = new float[HistoryLength];
        private readonly Line2D _line = new();
        private readonly Line2D _midline = new();
        private readonly Polygon2D _fill = new();
        private readonly float _min;
        private readonly float _max;
        private readonly Color _accent;
        private readonly Vector2[] _points = new Vector2[HistoryLength + 2];
        private Vector2 _lastSize;
        private int _count;
        private int _head;

        public Sparkline(float min, float max, Color accent)
        {
            _min = min;
            _max = max;
            _accent = accent;

            // Drawn back to front: the reference line, the filled area, then the
            // trace. A bare 2px line read as a scribble; the fill gives the shape
            // a body and makes low values legible at a glance.
            _midline.Width = 1f;
            _midline.DefaultColor = MidlineColor;
            AddChild(_midline);

            _fill.Color = new Color(_accent, 0.10f);
            AddChild(_fill);

            _line.Width = 1.6f;
            _line.DefaultColor = _accent;
            _line.Antialiased = true;
            AddChild(_line);
        }

        public void Push(float value)
        {
            _samples[_head] = value;
            _head = (_head + 1) % HistoryLength;
            if (_count < HistoryLength)
                _count++;

            Rebuild();
        }

        public void SetAlert(bool alert)
        {
            var colour = alert ? AlertLine : _accent;
            _line.DefaultColor = colour;
            _fill.Color = new Color(colour, 0.10f);
        }

        private void Rebuild()
        {
            if (_count < 2)
                return;

            var size = Size;
            if (size.X <= 0f || size.Y <= 0f)
                size = CustomMinimumSize;

            // The fps axis is the one series that can legitimately exceed its
            // nominal ceiling, so let it grow rather than clip a 90 fps reading.
            float max = _max;
            for (int i = 0; i < _count; i++)
            {
                if (_samples[i] > max)
                    max = _samples[i];
            }

            float span = Math.Max(0.001f, max - _min);
            float stepX = size.X / Math.Max(1, _count - 1);
            float top = GraphInset;
            float plotHeight = Math.Max(1f, size.Y - GraphInset * 2);
            int oldest = (_head - _count + HistoryLength) % HistoryLength;

            var points = _points.AsSpan(0, _count);
            for (int i = 0; i < _count; i++)
            {
                float value = _samples[(oldest + i) % HistoryLength];
                float normalised = Math.Clamp((value - _min) / span, 0f, 1f);
                points[i] = new Vector2(i * stepX, top + plotHeight - normalised * plotHeight);
            }

            _line.SetPoints(points);
            _points[_count] = new Vector2(points[^1].X, top + plotHeight);
            _points[_count + 1] = new Vector2(points[0].X, top + plotHeight);
            _fill.SetPolygon(_points.AsSpan(0, _count + 2));

            if (size != _lastSize)
            {
                _lastSize = size;
                float midY = top + plotHeight * 0.5f;
                _midline.Points = new[] { new Vector2(0, midY), new Vector2(size.X, midY) };
            }
        }
    }
}
