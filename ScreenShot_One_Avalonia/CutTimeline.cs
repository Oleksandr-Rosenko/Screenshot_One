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
    /// Клік/перетягування поза ручками — перемотка; ручки тягнуться мишею.
    /// </summary>
    public class CutTimeline : Control
    {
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
            set { _cuts = value ?? Array.Empty<(double, double)>(); InvalidateVisual(); }
        }

        /// <summary>Перетягнули ручку: (початок, кінець).</summary>
        public event Action<double, double>? SelectionChanged;
        /// <summary>Перемотати на мілісекунду (клік або перетягування поза ручками).</summary>
        public event Action<double>? SeekRequested;
        /// <summary>Почали/закінчили перемотку перетягуванням — редактор ставить відео на паузу й відновлює.</summary>
        public event Action? ScrubStarted, ScrubEnded;

        private enum Drag { None, Start, End, Seek }
        private Drag _drag;

        private const double Top = 12, TrackH = 34, HandleW = 14, HitSlop = 12, Pad = 8, TicksH = 16;
        // Лінивий: геометрію можна створити лише після запуску Avalonia (не в статичному ініціалізаторі)
        private static Geometry? _scissors;
        private static Geometry Scissors => _scissors ??= Geometry.Parse(Material.Icons.MaterialIconDataProvider.GetData(Material.Icons.MaterialIconKind.ContentCut));

        static CutTimeline()
        {
            AffectsRender<CutTimeline>(DurationMsProperty, PositionMsProperty, SelectionStartMsProperty, SelectionEndMsProperty);
        }

        public CutTimeline()
        {
            Height = Top + TrackH + 4 + TicksH;
            ClipToBounds = false;
            Cursor = new Cursor(StandardCursorType.Hand);
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        private double Left => Pad;
        private double TrackWidth => Math.Max(1, Bounds.Width - 2 * Pad);
        private double X(double ms) => DurationMs <= 0 ? Left : Left + Math.Clamp(ms / DurationMs, 0, 1) * TrackWidth;
        private double Ms(double x) => DurationMs <= 0 ? 0 : Math.Clamp((x - Left) / TrackWidth, 0, 1) * DurationMs;

        private IBrush B(string key, string fallback) => AppTheme.Brush(this, key, new SolidColorBrush(Color.Parse(fallback)));
        private static IBrush Alpha(IBrush b, double opacity) =>
            b is ISolidColorBrush s ? new SolidColorBrush(s.Color, opacity) : b;

        public override void Render(DrawingContext ctx)
        {
            var accent = B("AccentBrush", "#2E8F6F");
            var danger = B("DangerBrush", "#B8432F");
            var border = B("PanelBorderBrush", "#808080");
            var panel = B("PanelBrush", "#FFFFFF");
            var ink = B("ToolbarIconBrush", "#202020");
            var muted = B("MutedTextBrush", "#808080");
            var onAccent = B("OnAccentBrush", "#FFFFFF");
            var face = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

            // Доріжка — те, що залишиться
            var track = new Rect(Left, Top, TrackWidth, TrackH);
            ctx.DrawRectangle(Alpha(accent, 0.20), new Pen(border, 1), track, 8, 8);

            // Вирізані шматки — червоне штрихування з ножицями
            foreach (var (s, e) in _cuts)
            {
                var r = new Rect(X(s), Top, Math.Max(2, X(e) - X(s)), TrackH);
                using (ctx.PushClip(r))
                {
                    ctx.DrawRectangle(Alpha(danger, 0.16), null, r);
                    var hatch = new Pen(Alpha(danger, 0.55), 2);
                    for (double k = r.X - TrackH; k < r.Right; k += 9)
                        ctx.DrawLine(hatch, new Point(k, r.Bottom), new Point(k + TrackH, r.Y));
                }
                ctx.DrawRectangle(null, new Pen(danger, 1.5), r, 4, 4);
                if (r.Width >= 26)
                {
                    var c = r.Center;
                    ctx.DrawEllipse(panel, null, c, 11, 11);
                    using (ctx.PushTransform(Matrix.CreateScale(16 / 24.0, 16 / 24.0) * Matrix.CreateTranslation(c.X - 8, c.Y - 8)))
                        ctx.DrawGeometry(danger, null, Scissors);
                }
            }

            // Виділений фрагмент: заливка, рамка зверху й знизу, ручки
            double xs = X(Math.Min(SelectionStartMs, SelectionEndMs)), xe = X(Math.Max(SelectionStartMs, SelectionEndMs));
            bool hasSelection = DurationMs > 0 && xe - xs >= 1;
            if (hasSelection)
            {
                ctx.DrawRectangle(Alpha(accent, 0.30), null, new Rect(xs, Top, xe - xs, TrackH));
                var edge = new Pen(accent, 2.5);
                ctx.DrawLine(edge, new Point(xs, Top + 1), new Point(xe, Top + 1));
                ctx.DrawLine(edge, new Point(xs, Top + TrackH - 1), new Point(xe, Top + TrackH - 1));
                foreach (var x in new[] { xs, xe })
                {
                    ctx.DrawRectangle(accent, null, new Rect(x - HandleW / 2, Top - 4, HandleW, TrackH + 8), 5, 5);
                    var grip = new Pen(onAccent, 1.5);
                    ctx.DrawLine(grip, new Point(x - 1.5, Top + 10), new Point(x - 1.5, Top + TrackH - 10));
                    ctx.DrawLine(grip, new Point(x + 1.5, Top + 10), new Point(x + 1.5, Top + TrackH - 10));
                }
            }

            // Поточний кадр
            double xp = X(PositionMs);
            ctx.DrawRectangle(ink, null, new Rect(xp - 1, Top - 7, 2, TrackH + 14), 1, 1);
            ctx.DrawEllipse(ink, null, new Point(xp, Top - 6), 6, 6);

            // Підпис виділеного (поверх лінії кадру)
            if (hasSelection)
            {
                var ft = new FormattedText($"{VideoCutPlan.Format(SelectionStartMs)} – {VideoCutPlan.Format(SelectionEndMs)}",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 11, onAccent);
                double w = ft.Width + 14, lx = Math.Clamp((xs + xe - w) / 2, 0, Math.Max(0, Bounds.Width - w));
                ctx.DrawRectangle(accent, null, new Rect(lx, Top - 12, w, ft.Height + 2), 6, 6);
                ctx.DrawText(ft, new Point(lx + 7, Top - 11));
            }

            // Позначки часу під шкалою
            if (DurationMs > 0)
            {
                double step = TickStepMs(DurationMs, TrackWidth);
                for (double t = 0; t <= DurationMs + 1; t += step)
                {
                    var ft = new FormattedText(VideoCutPlan.Format(t)[..5], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        new Typeface(FontFamily.Default), 11, muted);
                    double tx = Math.Clamp(X(t) - ft.Width / 2, 0, Math.Max(0, Bounds.Width - ft.Width));
                    ctx.DrawText(ft, new Point(tx, Top + TrackH + 4));
                }
            }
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
            if (ds <= HitSlop || de <= HitSlop)
                _drag = ds < de || (ds == de && x < xs) ? Drag.Start : Drag.End;
            else
            {
                _drag = Drag.Seek;
                ScrubStarted?.Invoke();
                SeekRequested?.Invoke(Ms(x));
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
                bool nearHandle = Math.Abs(x - X(SelectionStartMs)) <= HitSlop || Math.Abs(x - X(SelectionEndMs)) <= HitSlop;
                Cursor = new Cursor(nearHandle ? StandardCursorType.SizeWestEast : StandardCursorType.Hand);
                return;
            }
            double ms = Ms(x);
            switch (_drag)
            {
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
            if (_drag == Drag.Seek) ScrubEnded?.Invoke();
            _drag = Drag.None;
        }
    }
}
