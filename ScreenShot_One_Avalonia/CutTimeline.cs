using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace ScreenShot_One_Avalonia
{
    /// <summary>
    /// Шкала відеоредактора (3.5.0) — одна замість двох (раніше: повзунок відтворення + окрема смуга обрізки).
    /// Показує все відео, поточний кадр (лінія з кружечком), виділений фрагмент (рамка з ручками й часом)
    /// і вже вирізані шматки (червоне штрихування з ножицями). Час — у мілісекундах.
    /// Клік поза ручками — перемотка; перетягування по шкалі — нове виділення (3.5.2); ручки тягнуться мишею.
    /// </summary>
    /// <summary>Що означає виділення на шкалі: нічого (немає), «буде вирізано» чи «залишиться» (обрізати краї).</summary>
    public enum CutTimelineMode { None, Cut, Trim }

    public class CutTimeline : Control
    {
        public static readonly StyledProperty<CutTimelineMode> ModeProperty = AvaloniaProperty.Register<CutTimeline, CutTimelineMode>(nameof(Mode));
        public CutTimelineMode Mode { get => GetValue(ModeProperty); set => SetValue(ModeProperty, value); }

        public static readonly StyledProperty<double> DurationMsProperty = AvaloniaProperty.Register<CutTimeline, double>(nameof(DurationMs));
        public static readonly StyledProperty<double> PositionMsProperty = AvaloniaProperty.Register<CutTimeline, double>(nameof(PositionMs));
        public static readonly StyledProperty<double> SelectionStartMsProperty = AvaloniaProperty.Register<CutTimeline, double>(nameof(SelectionStartMs));
        public static readonly StyledProperty<double> SelectionEndMsProperty = AvaloniaProperty.Register<CutTimeline, double>(nameof(SelectionEndMs));

        public double DurationMs { get => GetValue(DurationMsProperty); set => SetValue(DurationMsProperty, value); }
        public double PositionMs { get => GetValue(PositionMsProperty); set => SetValue(PositionMsProperty, value); }
        public double SelectionStartMs { get => GetValue(SelectionStartMsProperty); set => SetValue(SelectionStartMsProperty, value); }
        public double SelectionEndMs { get => GetValue(SelectionEndMsProperty); set => SetValue(SelectionEndMsProperty, value); }

        private IReadOnlyList<(double Start, double End)> _cuts = Array.Empty<(double, double)>();
        /// <summary>Вирізані шматки (з VideoCutPlan).</summary>
        public IReadOnlyList<(double Start, double End)> Cuts
        {
            get => _cuts;
            set { _cuts = value ?? Array.Empty<(double, double)>(); _static = null; InvalidateVisual(); }
        }

        /// <summary>Перетягнули ручку: (початок, кінець).</summary>
        public event Action<double, double>? SelectionChanged;
        /// <summary>Перемотати на мілісекунду (клік або перетягування поза ручками).</summary>
        public event Action<double>? SeekRequested;
        /// <summary>Почали/закінчили перетягування (шкали чи ручки) — редактор ставить відео на паузу й відновлює.</summary>
        public event Action? ScrubStarted, ScrubEnded;

        private enum Drag { None, Start, End, Seek, Create }
        private Drag _drag;
        private double _pressX, _pressMs;
        private const double CreateThreshold = 5;

        /// <summary>Є виділення (не порожнє): ручки показуються й тягнуться.</summary>
        public bool HasSelection => DurationMs > 0 && Math.Abs(SelectionEndMs - SelectionStartMs) >= 1;

        private const double Top = 12, TrackH = 34, HandleW = 14, HitSlop = 12, Pad = 8, TicksH = 16;
        // Лінивий: геометрію можна створити лише після запуску Avalonia (не в статичному ініціалізаторі)
        private static Geometry? _scissors;
        private static Geometry Scissors => _scissors ??= Geometry.Parse(Material.Icons.MaterialIconDataProvider.GetData(Material.Icons.MaterialIconKind.ContentCut));

        static CutTimeline()
        {
            AffectsRender<CutTimeline>(DurationMsProperty, PositionMsProperty, SelectionStartMsProperty, SelectionEndMsProperty, ModeProperty);
        }

        // Лінивий кеш курсорів (не статичний ініціалізатор: курсор можна створити лише після запуску Avalonia)
        private static Cursor? _hand, _resize;
        private static Cursor HandCursor => _hand ??= new Cursor(StandardCursorType.Hand);
        private static Cursor ResizeCursor => _resize ??= new Cursor(StandardCursorType.SizeWestEast);

        public CutTimeline()
        {
            Height = Top + TrackH + 4 + TicksH;
            ClipToBounds = false;
            Cursor = HandCursor;
            ActualThemeVariantChanged += (_, _) => { _palette = null; _static = null; _labelText = null; InvalidateVisual(); };
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            // Доріжка, вирізки й позначки часу залежать лише від тривалості й ширини — перебудовуємо лише тоді
            if (change.Property == DurationMsProperty || change.Property == BoundsProperty) _static = null;
        }

        private double Left => Pad;
        private double TrackWidth => Math.Max(1, Bounds.Width - 2 * Pad);
        private double X(double ms) => DurationMs <= 0 ? Left : Left + Math.Clamp(ms / DurationMs, 0, 1) * TrackWidth;
        private double Ms(double x) => DurationMs <= 0 ? 0 : Math.Clamp((x - Left) / TrackWidth, 0, 1) * DurationMs;

        // ---- Кеш (3.5.0): під час відтворення шкала перемальовується ~40 разів на секунду, а змінюється лише
        // лінія кадру — пензлі, пера, штрихування й підписи не створюємо щоразу (раніше ~94 КБ сміття на кадр) ----

        private sealed class Palette
        {
            public readonly IBrush Accent, Danger, Panel, Ink, Muted, OnAccent, TrackFill, CutFill, SelFill, CutSelFill, TrimOutside;
            public readonly IPen TrackPen, HatchPen, CutPen, EdgePen, CutEdgePen, GripPen;
            public readonly Typeface Face = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), Plain = new(FontFamily.Default);

            public Palette(CutTimeline c)
            {
                IBrush B(string key, string fallback) => AppTheme.Brush(c, key, new SolidColorBrush(Color.Parse(fallback)));
                static IBrush Alpha(IBrush b, double opacity) => b is ISolidColorBrush s ? new SolidColorBrush(s.Color, opacity) : b;
                Accent = B("AccentBrush", "#2E8F6F"); Danger = B("DangerBrush", "#B8432F"); Panel = B("PanelBrush", "#FFFFFF");
                Ink = B("ToolbarIconBrush", "#202020"); Muted = B("MutedTextBrush", "#808080"); OnAccent = B("OnAccentBrush", "#FFFFFF");
                TrackFill = Alpha(Accent, 0.20); CutFill = Alpha(Danger, 0.16); SelFill = Alpha(Accent, 0.30);
                CutSelFill = Alpha(Danger, 0.32); TrimOutside = Alpha(Danger, 0.22); CutEdgePen = new Pen(Danger, 2.5);
                TrackPen = new Pen(B("PanelBorderBrush", "#808080"), 1); HatchPen = new Pen(Alpha(Danger, 0.55), 2);
                CutPen = new Pen(Danger, 1.5); EdgePen = new Pen(Accent, 2.5); GripPen = new Pen(OnAccent, 1.5);
            }
        }
        private Palette? _palette;
        private Palette Pal => _palette ??= new Palette(this);

        private sealed record StaticLayer(List<(Rect Rect, Geometry Hatch)> Cuts, List<(FormattedText Text, Point At)> Ticks);
        private StaticLayer? _static;

        private StaticLayer BuildStatic()
        {
            var p = Pal;
            var cuts = new List<(Rect, Geometry)>();
            foreach (var (s, e) in _cuts)
            {
                var r = new Rect(X(s), Top, Math.Max(2, X(e) - X(s)), TrackH);
                var hatch = new StreamGeometry();
                using (var g = hatch.Open())
                    for (double k = r.X - TrackH; k < r.Right; k += 9)
                    {
                        g.BeginFigure(new Point(k, r.Bottom), false);
                        g.LineTo(new Point(k + TrackH, r.Y));
                        g.EndFigure(false);
                    }
                cuts.Add((r, hatch));
            }
            var ticks = new List<(FormattedText, Point)>();
            if (DurationMs > 0)
            {
                double step = TickStepMs(DurationMs, TrackWidth);
                for (double t = 0; t <= DurationMs + 1; t += step)
                {
                    var ft = new FormattedText(VideoCutPlan.Format(t)[..5], CultureInfo.InvariantCulture, FlowDirection.LeftToRight, p.Plain, 11, p.Muted);
                    ticks.Add((ft, new Point(Math.Clamp(X(t) - ft.Width / 2, 0, Math.Max(0, Bounds.Width - ft.Width)), Top + TrackH + 4)));
                }
            }
            return new StaticLayer(cuts, ticks);
        }

        private (double Start, double End) _labelKey = (-1, -1);
        private FormattedText? _labelText;

        public override void Render(DrawingContext ctx)
        {
            var p = Pal;
            var layer = _static ??= BuildStatic();

            // Доріжка — те, що залишиться
            ctx.DrawRectangle(p.TrackFill, p.TrackPen, new Rect(Left, Top, TrackWidth, TrackH), 8, 8);

            // Вирізані шматки — червоне штрихування з ножицями
            foreach (var (r, hatch) in layer.Cuts)
            {
                using (ctx.PushClip(r))
                {
                    ctx.DrawRectangle(p.CutFill, null, r);
                    ctx.DrawGeometry(null, p.HatchPen, hatch);
                }
                ctx.DrawRectangle(null, p.CutPen, r, 4, 4);
                if (r.Width >= 26)
                {
                    var c = r.Center;
                    ctx.DrawEllipse(p.Panel, null, c, 11, 11);
                    using (ctx.PushTransform(Matrix.CreateScale(16 / 24.0, 16 / 24.0) * Matrix.CreateTranslation(c.X - 8, c.Y - 8)))
                        ctx.DrawGeometry(p.Danger, null, Scissors);
                }
            }

            // Виділений фрагмент: заливка, рамка зверху й знизу, ручки
            double xs = X(Math.Min(SelectionStartMs, SelectionEndMs)), xe = X(Math.Max(SelectionStartMs, SelectionEndMs));
            bool hasSelection = DurationMs > 0 && xe - xs >= 1;
            // Режим вирізання — виділене червоне (буде вирізано); «обрізати краї» — виділене зелене, решта затінена червоним
            bool cutMode = Mode == CutTimelineMode.Cut;
            IBrush selColor = cutMode ? p.Danger : p.Accent;
            if (hasSelection)
            {
                if (Mode == CutTimelineMode.Trim)
                {
                    ctx.DrawRectangle(p.TrimOutside, null, new Rect(Left, Top, Math.Max(0, xs - Left), TrackH));
                    ctx.DrawRectangle(p.TrimOutside, null, new Rect(xe, Top, Math.Max(0, Left + TrackWidth - xe), TrackH));
                }
                ctx.DrawRectangle(cutMode ? p.CutSelFill : p.SelFill, null, new Rect(xs, Top, xe - xs, TrackH));
                var edge = cutMode ? p.CutEdgePen : p.EdgePen;
                ctx.DrawLine(edge, new Point(xs, Top + 1), new Point(xe, Top + 1));
                ctx.DrawLine(edge, new Point(xs, Top + TrackH - 1), new Point(xe, Top + TrackH - 1));
                DrawHandle(ctx, p, xs, selColor);
                DrawHandle(ctx, p, xe, selColor);
            }

            // Поточний кадр
            double xp = X(PositionMs);
            ctx.DrawRectangle(p.Ink, null, new Rect(xp - 1, Top - 7, 2, TrackH + 14), 1, 1);
            ctx.DrawEllipse(p.Ink, null, new Point(xp, Top - 6), 6, 6);

            // Підпис виділеного (поверх лінії кадру); текст перебудовується, лише коли змінились межі
            if (hasSelection)
            {
                if (_labelText == null || _labelKey != (SelectionStartMs, SelectionEndMs))
                {
                    _labelKey = (SelectionStartMs, SelectionEndMs);
                    _labelText = new FormattedText($"{VideoCutPlan.Format(SelectionStartMs)} – {VideoCutPlan.Format(SelectionEndMs)}",
                        CultureInfo.InvariantCulture, FlowDirection.LeftToRight, p.Face, 11, p.OnAccent);
                }
                double w = _labelText.Width + 14, lx = Math.Clamp((xs + xe - w) / 2, 0, Math.Max(0, Bounds.Width - w));
                ctx.DrawRectangle(selColor, null, new Rect(lx, Top - 12, w, _labelText.Height + 2), 6, 6);
                ctx.DrawText(_labelText, new Point(lx + 7, Top - 11));
            }

            // Позначки часу під шкалою
            foreach (var (text, at) in layer.Ticks) ctx.DrawText(text, at);
        }

        private static void DrawHandle(DrawingContext ctx, Palette p, double x, IBrush color)
        {
            ctx.DrawRectangle(color, null, new Rect(x - HandleW / 2, Top - 4, HandleW, TrackH + 8), 5, 5);
            ctx.DrawLine(p.GripPen, new Point(x - 1.5, Top + 10), new Point(x - 1.5, Top + TrackH - 10));
            ctx.DrawLine(p.GripPen, new Point(x + 1.5, Top + 10), new Point(x + 1.5, Top + TrackH - 10));
        }

        /// <summary>Крок позначок: «круглий» (1, 2, 5, 10, 15, 30 с, 1, 2, 5, 10 хв), щоб їх було не більше ~8.</summary>
        public static double TickStepMs(double durationMs, double width)
        {
            int max = Math.Max(2, (int)(width / 110));
            foreach (var s in new[] { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600 })
                if (durationMs / (s * 1000.0) <= max) return s * 1000.0;
            return 3600_000;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || DurationMs <= 0) return;
            double x = e.GetPosition(this).X;
            double xs = X(SelectionStartMs), xe = X(SelectionEndMs);
            double ds = Math.Abs(x - xs), de = Math.Abs(x - xe);
            ScrubStarted?.Invoke();
            _pressX = x;
            _pressMs = Ms(x);
            if (HasSelection && (ds <= HitSlop || de <= HitSlop))
                _drag = ds < de || (ds == de && x < xs) ? Drag.Start : Drag.End;
            else
            {
                // Клік — перемотка; якщо потягнуть далі кількох пікселів — нове виділення
                _drag = Drag.Seek;
                SeekRequested?.Invoke(_pressMs);
            }
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            double x = e.GetPosition(this).X;
            if (_drag == Drag.None)
            {
                bool nearHandle = HasSelection && (Math.Abs(x - X(SelectionStartMs)) <= HitSlop || Math.Abs(x - X(SelectionEndMs)) <= HitSlop);
                var want = nearHandle ? ResizeCursor : HandCursor;
                if (!ReferenceEquals(Cursor, want)) Cursor = want;
                return;
            }
            double ms = Ms(x);
            if (_drag == Drag.Seek && Math.Abs(x - _pressX) > CreateThreshold) _drag = Drag.Create;
            switch (_drag)
            {
                case Drag.Create:
                    SelectionChanged?.Invoke(Math.Min(_pressMs, ms), Math.Max(_pressMs, ms));
                    break;
                case Drag.Start: SelectionChanged?.Invoke(Math.Min(ms, SelectionEndMs), SelectionEndMs); break;
                case Drag.End: SelectionChanged?.Invoke(SelectionStartMs, Math.Max(ms, SelectionStartMs)); break;
                case Drag.Seek: SeekRequested?.Invoke(ms); break;
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            EndDrag();
            e.Pointer.Capture(null);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            EndDrag();
        }

        private void EndDrag()
        {
            if (_drag != Drag.None) ScrubEnded?.Invoke();
            _drag = Drag.None;
        }
    }
}
