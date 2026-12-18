using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Svg;
using RimePPT.Core.Ink;
using Windows.Foundation;
using Windows.UI;

namespace RimePPT.Windows;

/// <summary>One historical bitmap for the current page. Live ink stays at native drawing DPI.</summary>
public sealed class InkRenderer : IDisposable
{
    private const double CacheBudgetBytes = 64 * 1024 * 1024;
    private readonly CanvasDevice _device;
    private readonly Func<IReadOnlyList<StrokeData>> _strokes;
    private readonly Func<IReadOnlyList<StrokeData>> _preview;
    private readonly List<StrokeData> _pending = new();
    private readonly Dictionary<StrokeData, CanvasGeometry> _geometries = new();
    private readonly CanvasStrokeStyle _style = new() { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
    private CanvasRenderTarget? _history;
    private CanvasRenderTarget? _outgoing;
    private InkPageTransition? _transition;
    private InkReplayPlan? _replay;
    private InkReplayPlan? _retract;
    private int _replayedCount;
    private long _started;
    private InkViewport _viewport;
    private bool _dirty = true;
    private readonly CanvasSvgDocument _eraserLight, _eraserDark;
    public bool IsDark { get; set; }
    public Vector2? EraserPosition { get; set; }
    public IReadOnlyList<Vector2> EraserPositions { get; set; } = Array.Empty<Vector2>();
    public Vector2 EraserSize { get; set; } = new(56, 72);
    public bool IsAnimating => _transition is not null || _retract is not null;

    public InkRenderer(CanvasDevice device, Func<IReadOnlyList<StrokeData>> strokes, Func<IReadOnlyList<StrokeData>> preview)
    {
        _device = device; _strokes = strokes; _preview = preview;
        _eraserLight = CanvasSvgDocument.LoadFromXml(device, System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Eraser-Light.svg")));
        _eraserDark = CanvasSvgDocument.LoadFromXml(device, System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Eraser-Dark.svg")));
    }
    public void InvalidateSlide() { _dirty = true; _pending.Clear(); }
    // Exercise the live stroke path on this device without touching document or undo state.
    internal void WarmPen()
    {
        var viewport = new InkViewport(32, 32);
        var input = new InkInputSession { Viewport = viewport };
        var pen = new InkToolSnapshot(InkTool.Pen, 1, new byte[] { 255, 0, 0, 0 }, 4);
        input.Begin(1, new InkSample(new Vector2(4, 4), 1, InkDevice.Mouse), pen);
        using var target = new CanvasRenderTarget(_device, 32, 32, 96);
        using var session = target.CreateDrawingSession();
        DrawStroke(session, input.Preview!, viewport, false);
        input.Move(1, new[] { new InkSample(new Vector2(12, 16), 2, InkDevice.Mouse),
            new InkSample(new Vector2(26, 24), 3, InkDevice.Mouse) });
        DrawStroke(session, input.Preview!, viewport, false);
    }

    public void Commit(StrokeData stroke) { if (!_dirty) _pending.Add(stroke); }

    public void BeginSlideTransition(InkViewport viewport, IReadOnlyList<StrokeData> incoming, InkPageAnimationMode mode, int fadeMs, int replayMs)
    {
        if (mode == InkPageAnimationMode.None || !viewport.IsValid) { CancelAnimation(); return; }
        EnsureHistory(viewport);
        var previous = Frame();
        InkReplayPlan? outgoingRetraction = mode == InkPageAnimationMode.Retract
            ? new InkReplayPlan(SnapshotVisibleInk(viewport, previous), viewport) : null;
        CanvasRenderTarget? snapshot = null;
        if (mode != InkPageAnimationMode.Retract && previous.DrawIncoming && previous.IncomingOpacity > 0 && _strokes().Count > 0)
        {
            snapshot = new CanvasRenderTarget(_device, viewport.WidthDip, viewport.HeightDip, _history!.Dpi);
            using var target = snapshot.CreateDrawingSession();
            target.Clear(default(Color));
            DrawCurrentInk(target, viewport, previous);
        }
        // Keep only the currently visible incoming ink on rapid flips, never an earlier page's fading bitmap.
        CancelAnimation(); _outgoing = snapshot; _retract = outgoingRetraction;
        _replay = mode == InkPageAnimationMode.Replay ? new InkReplayPlan(incoming, viewport) : null;
        bool hasIncoming = false;
        foreach (var stroke in incoming) if (stroke.Dots.Count > 0) { hasIncoming = true; break; }
        _transition = new(mode, fadeMs, replayMs, snapshot is not null || _retract?.TotalLength > 0, hasIncoming);
        _started = Stopwatch.GetTimestamp(); _replayedCount = 0;
        if (_transition.At(0).IsComplete) CancelAnimation();
        InvalidateSlide();
    }

    private IReadOnlyList<StrokeData> SnapshotVisibleInk(InkViewport viewport, InkAnimationFrame frame)
    {
        var visible = new List<StrokeData>();
        if (!frame.DrawIncoming || frame.IncomingOpacity <= 0) return visible;
        StrokeData Copy(StrokeData stroke, int points) => new()
        {
            Id = stroke.Id, SlideIndex = stroke.SlideIndex, Argb = (byte[])stroke.Argb.Clone(),
            ThicknessDips = stroke.ThicknessDips, LineStyle = stroke.LineStyle,
            Dots = stroke.Dots.Take(points).Select(p => new StrokeData.Dot { X = p.X, Y = p.Y }).ToList()
        };
        if (_replay is null)
            foreach (var stroke in _strokes()) visible.Add(Copy(stroke, stroke.Dots.Count));
        else
        {
            var prefix = _replay.At(frame.ReplayProgress);
            for (int i = 0; i < prefix.CompletedStrokes; i++) visible.Add(Copy(_replay.Strokes[i], _replay.Strokes[i].Dots.Count));
            if (prefix.PartialStroke is { } partial)
            {
                var copy = Copy(partial, prefix.VisiblePoints);
                if (prefix.Tail is { } tail) copy.Dots.Add(new() { X = tail.X / viewport.WidthDip, Y = tail.Y / viewport.HeightDip });
                visible.Add(copy);
            }
        }
        return visible;
    }

    public void CancelAnimation()
    {
        if (_transition is null && _outgoing is null && _replay is null && _retract is null) return;
        _retract = null;
        _outgoing?.Dispose(); _outgoing = null; _transition = null; _replay = null; _replayedCount = 0;
        InvalidateSlide();
    }

    private InkAnimationFrame Frame()
    {
        var frame = _transition?.At(Stopwatch.GetElapsedTime(_started).TotalMilliseconds) ?? new InkAnimationFrame(0, 1, 1, true);
        if (frame.IsComplete && _transition is not null) CancelAnimation();
        return frame;
    }

    private void EnsureHistory(InkViewport viewport)
    {
        if (_history is null || viewport != _viewport)
        {
            CancelAnimation();
            _history?.Dispose(); _history = null; _viewport = viewport;
            ClearGeometries();
            double pixels = (double)viewport.WidthDip * viewport.HeightDip * viewport.Scale * viewport.Scale;
            // Leave room for integer pixel rounding at the budget boundary.
            double reduction = Math.Min(1, Math.Sqrt((CacheBudgetBytes - 128 * 1024) / Math.Max(4, pixels * 4)));
            reduction = Math.Min(reduction, _device.MaximumBitmapSizeInPixels / (Math.Max(viewport.WidthDip, viewport.HeightDip) * viewport.Scale));
            float dpi = (float)(96 * viewport.Scale * reduction);
            _history = new CanvasRenderTarget(_device, viewport.WidthDip, viewport.HeightDip, dpi);
            _dirty = true;
            InkDiagnostics.Write(new { kind = "cache", widthPixels = _history.SizeInPixels.Width, heightPixels = _history.SizeInPixels.Height,
                bytes = (long)_history.SizeInPixels.Width * _history.SizeInPixels.Height * 4, dpi });
        }
    }

    private void DrawCurrentInk(CanvasDrawingSession session, InkViewport viewport, InkAnimationFrame frame)
    {
        InkReplayFrame? replayFrame = _replay?.At(frame.ReplayProgress);
        if (_dirty || _pending.Count > 0 || replayFrame is { } replay && replay.CompletedStrokes > _replayedCount)
        {
            using var target = _history!.CreateDrawingSession();
            if (_dirty)
            {
                target.Clear(default(Color));
                var strokes = _strokes();
                var retained = new HashSet<StrokeData>(strokes);
                var obsolete = new List<StrokeData>();
                foreach (var pair in _geometries)
                    if (!retained.Contains(pair.Key)) { pair.Value.Dispose(); obsolete.Add(pair.Key); }
                foreach (var stroke in obsolete) _geometries.Remove(stroke);
                if (replayFrame is null) foreach (var stroke in strokes) DrawStroke(target, stroke, viewport, true);
                _replayedCount = 0;
            }
            else if (replayFrame is null) foreach (var stroke in _pending) DrawStroke(target, stroke, viewport, true);
            if (replayFrame is { } partial)
                while (_replayedCount < partial.CompletedStrokes) DrawStroke(target, _replay!.Strokes[_replayedCount++], viewport, true);
            _pending.Clear(); _dirty = false;
        }
        session.DrawImage(_history!, Vector2.Zero, new Rect(0, 0, viewport.WidthDip, viewport.HeightDip), frame.IncomingOpacity);
        if (replayFrame is { PartialStroke: { } partialStroke } prefix) DrawPrefix(session, partialStroke, prefix, viewport);
    }

    public void Draw(CanvasDrawingSession session, InkViewport viewport)
    {
        if (!viewport.IsValid) return;
        EnsureHistory(viewport);
        var frame = Frame();
        if (_retract is not null && frame.OutgoingOpacity > 0)
        {
            var prefix = _retract.AtReverse(frame.ReplayProgress);
            for (int i = 0; i < prefix.CompletedStrokes; i++) DrawStroke(session, _retract.Strokes[i], viewport, false);
            if (prefix.PartialStroke is { } partial) DrawPrefix(session, partial, prefix, viewport);
        }
        if (_outgoing is not null && frame.OutgoingOpacity > 0)
            session.DrawImage(_outgoing, Vector2.Zero, new Rect(0, 0, viewport.WidthDip, viewport.HeightDip), frame.OutgoingOpacity);
        if (frame.DrawIncoming) DrawCurrentInk(session, viewport, frame);
        foreach (var live in _preview()) DrawStroke(session, live, viewport, false);
        if (EraserPositions.Count > 0) { foreach (var position in EraserPositions) DrawEraser(session, position); }
        else if (EraserPosition is { } position) DrawEraser(session, position);
    }

    private void DrawPrefix(CanvasDrawingSession session, StrokeData stroke, InkReplayFrame prefix, InkViewport viewport)
    {
        if (prefix.VisiblePoints == 0 || stroke.Argb.Length != 4) return;
        var color = Color.FromArgb(stroke.Argb[0], stroke.Argb[1], stroke.Argb[2], stroke.Argb[3]);
        if (stroke.LineStyle == InkLineStyle.Highlighter) color.A = 96;
        var first = viewport.ToDip(stroke.Dots[0]);
        if (prefix.VisiblePoints == 1 && prefix.Tail is null) { session.FillCircle(first, stroke.ThicknessDips / 2, color); return; }
        using var builder = new CanvasPathBuilder(_device);
        builder.BeginFigure(first);
        for (int i = 1; i < prefix.VisiblePoints; i++) builder.AddLine(viewport.ToDip(stroke.Dots[i]));
        if (prefix.Tail is { } tail) builder.AddLine(tail);
        builder.EndFigure(CanvasFigureLoop.Open);
        using var geometry = CanvasGeometry.CreatePath(builder);
        ApplyStyle(stroke);
        if (stroke.LineStyle == InkLineStyle.Highlighter) color.A = 96;
        session.DrawGeometry(geometry, color, stroke.ThicknessDips, _style);
    }

    private void DrawStroke(CanvasDrawingSession session, StrokeData stroke, InkViewport viewport, bool cache)
    {
        if (stroke.Dots.Count == 0 || stroke.Argb.Length != 4) return;
        var color = Color.FromArgb(stroke.Argb[0], stroke.Argb[1], stroke.Argb[2], stroke.Argb[3]);
        if (stroke.LineStyle == InkLineStyle.Highlighter) color.A = 96;
        float width = stroke.ThicknessDips;
        if (stroke.Dots.Count == 1)
        {
            session.FillCircle(viewport.ToDip(stroke.Dots[0]), width / 2, color);
            return;
        }
        if (!cache || !_geometries.TryGetValue(stroke, out var geometry))
        {
            using var builder = new CanvasPathBuilder(_device);
            builder.BeginFigure(viewport.ToDip(stroke.Dots[0]));
            for (int i = 1; i < stroke.Dots.Count; i++) builder.AddLine(viewport.ToDip(stroke.Dots[i]));
            builder.EndFigure(CanvasFigureLoop.Open);
            geometry = CanvasGeometry.CreatePath(builder);
            if (cache) _geometries.Add(stroke, geometry);
        }
        ApplyStyle(stroke);
        if (stroke.LineStyle == InkLineStyle.Highlighter) color.A = 96;
        try { session.DrawGeometry(geometry, color, width, _style); }
        finally { if (!cache) geometry.Dispose(); }
    }

    private void DrawEraser(CanvasDrawingSession session, Vector2 point)
    {
        var transform = session.Transform;
        try
        {
            // SVG 的设计尺寸固定；显式缩放几何，使光标尺寸与擦除范围一致。
            session.Transform = Matrix3x2.CreateScale(EraserSize.X / 56, EraserSize.Y / 72)
                * Matrix3x2.CreateTranslation(point - EraserSize / 2) * transform;
            session.DrawSvg(IsDark ? _eraserDark : _eraserLight, new Size(56, 72));
        }
        finally { session.Transform = transform; }
    }
    private void ApplyStyle(StrokeData stroke)
    {
        _style.DashCap = CanvasCapStyle.Round;
        _style.DashStyle = stroke.LineStyle switch
        { InkLineStyle.Dash => CanvasDashStyle.Dash, InkLineStyle.Dot => CanvasDashStyle.Dot,
          InkLineStyle.DashDot => CanvasDashStyle.DashDot, _ => CanvasDashStyle.Solid };
    }

    private void ClearGeometries() { foreach (var geometry in _geometries.Values) geometry.Dispose(); _geometries.Clear(); }
    public void Dispose() { CancelAnimation(); _history?.Dispose(); _history = null; _pending.Clear(); ClearGeometries(); _style.Dispose(); _eraserLight.Dispose(); _eraserDark.Dispose(); }
}
