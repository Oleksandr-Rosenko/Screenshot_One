using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;

namespace ScreenShot_One_Avalonia
{
    /// <summary>Контекст полотна для поліморфних інструментів малювання (<see cref="IShapeTool"/>).</summary>
    public sealed class ShapeToolContext
    {
        public required Canvas Canvas { get; init; }
        public required Func<IBrush> GetBrush { get; init; }
        public required Func<double> GetStrokeWidth { get; init; }
        public required Action<Control> CommitShape { get; init; }
        public required Action<Rect> ApplyBlur { get; init; }
        public required Action<Rect> ApplyPixelate { get; init; }
        public required Action<Rect> AddSpotlight { get; init; }
        public required Func<Control> CreateStamp { get; init; }
    }

    /// <summary>Інтерфейс інструмента малювання фігур на полотні редактора.</summary>
    public interface IShapeTool
    {
        bool IsDrawing { get; }
        /// <summary>Повертає true, якщо інструмент почав перетягування й потребує захоплення курсора.</summary>
        bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers);
        void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers);
        void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers);
        void Cancel(ShapeToolContext ctx);
    }

    /// <summary>Нумерований штамп (1, 2, 3...) — ставиться одним кліком.</summary>
    public sealed class StampTool : IShapeTool
    {
        public bool IsDrawing => false;

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            var group = ctx.CreateStamp();
            double halfW = group.Width > 0 ? group.Width / 2.0 : 14.0;
            double halfH = group.Height > 0 ? group.Height / 2.0 : 14.0;
            Canvas.SetLeft(group, pos.X - halfW);
            Canvas.SetTop(group, pos.Y - halfH);
            ctx.Canvas.Children.Add(group);
            ctx.CommitShape(group);
            return false;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers) { }
        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers) { }
        public void Cancel(ShapeToolContext ctx) { }
    }

    /// <summary>Прямокутник.</summary>
    public sealed class RectangleTool : IShapeTool
    {
        private Rectangle? _rect;
        private Point _start;
        public bool IsDrawing => _rect != null;

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            _start = pos;
            _rect = new Rectangle
            {
                Stroke = ctx.GetBrush(),
                StrokeThickness = ctx.GetStrokeWidth(),
                Fill = Brushes.Transparent,
                Width = 1,
                Height = 1
            };
            Canvas.SetLeft(_rect, pos.X);
            Canvas.SetTop(_rect, pos.Y);
            ctx.Canvas.Children.Add(_rect);
            return true;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_rect == null) return;
            double x = Math.Min(pos.X, _start.X), y = Math.Min(pos.Y, _start.Y);
            _rect.Width = Math.Max(1, Math.Max(pos.X, _start.X) - x);
            _rect.Height = Math.Max(1, Math.Max(pos.Y, _start.Y) - y);
            Canvas.SetLeft(_rect, x);
            Canvas.SetTop(_rect, y);
            _rect.InvalidateMeasure();
            _rect.InvalidateVisual();
        }

        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_rect == null) return;
            var r = _rect;
            _rect = null;
            if (r.Width <= 2) ctx.Canvas.Children.Remove(r);
            else ctx.CommitShape(r);
        }

        public void Cancel(ShapeToolContext ctx)
        {
            if (_rect != null) { ctx.Canvas.Children.Remove(_rect); _rect = null; }
        }
    }

    /// <summary>Еліпс / коло.</summary>
    public sealed class EllipseTool : IShapeTool
    {
        private Ellipse? _ellipse;
        private Point _start;
        public bool IsDrawing => _ellipse != null;

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            _start = pos;
            _ellipse = new Ellipse
            {
                Stroke = ctx.GetBrush(),
                StrokeThickness = ctx.GetStrokeWidth(),
                Fill = Brushes.Transparent,
                Width = 1,
                Height = 1,
                Tag = ShapeType.Ellipse
            };
            Canvas.SetLeft(_ellipse, pos.X);
            Canvas.SetTop(_ellipse, pos.Y);
            ctx.Canvas.Children.Add(_ellipse);
            return true;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_ellipse == null) return;
            double ex = Math.Min(pos.X, _start.X), ey = Math.Min(pos.Y, _start.Y);
            _ellipse.Width = Math.Max(1, Math.Max(pos.X, _start.X) - ex);
            _ellipse.Height = Math.Max(1, Math.Max(pos.Y, _start.Y) - ey);
            Canvas.SetLeft(_ellipse, ex);
            Canvas.SetTop(_ellipse, ey);
        }

        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_ellipse == null) return;
            var ell = _ellipse;
            _ellipse = null;
            if (ell.Width <= 2 && ell.Height <= 2) ctx.Canvas.Children.Remove(ell);
            else ctx.CommitShape(ell);
        }

        public void Cancel(ShapeToolContext ctx)
        {
            if (_ellipse != null) { ctx.Canvas.Children.Remove(_ellipse); _ellipse = null; }
        }
    }

    /// <summary>Пряма лінія (із Shift — прив'язка до 45°).</summary>
    public sealed class LineTool : IShapeTool
    {
        private Polyline? _line;
        private Point _start;
        public bool IsDrawing => _line != null;

        public static Point SnapTo45(Point a, Point b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1) return b;
            double angle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
            return new Point(a.X + len * Math.Cos(angle), a.Y + len * Math.Sin(angle));
        }

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            _start = pos;
            _line = new Polyline
            {
                Stroke = ctx.GetBrush(),
                StrokeThickness = ctx.GetStrokeWidth(),
                StrokeLineCap = PenLineCap.Round,
                Tag = ShapeType.Line,
                Points = new AvaloniaList<Point> { pos, pos }
            };
            ctx.Canvas.Children.Add(_line);
            return true;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_line == null) return;
            var end = (modifiers & KeyModifiers.Shift) != 0 ? SnapTo45(_start, pos) : pos;
            _line.Points = new AvaloniaList<Point> { _start, end };
            _line.InvalidateMeasure();
            _line.InvalidateVisual();
        }

        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_line == null) return;
            var line = _line;
            _line = null;
            var lp = line.Points;
            double len = lp.Count > 1 ? Math.Sqrt(Math.Pow(lp[1].X - lp[0].X, 2) + Math.Pow(lp[1].Y - lp[0].Y, 2)) : 0;
            if (len <= 3) ctx.Canvas.Children.Remove(line);
            else ctx.CommitShape(line);
        }

        public void Cancel(ShapeToolContext ctx)
        {
            if (_line != null) { ctx.Canvas.Children.Remove(_line); _line = null; }
        }
    }

    /// <summary>Стрілка з наконечником.</summary>
    public sealed class ArrowTool : IShapeTool
    {
        private Polyline? _arrow;
        private Point _start;
        public bool IsDrawing => _arrow != null;

        public static void AppendArrowHead(IList<Point> pts, Point start, Point end, double strokeWidth = 3)
        {
            if (Math.Abs(start.X - end.X) < 1 && Math.Abs(start.Y - end.Y) < 1) return;
            double angle = Math.Atan2(end.Y - start.Y, end.X - start.X);
            double headLen = Math.Max(12, strokeWidth * 4);
            double headAngle = Math.PI / 6;
            Point p1 = new(end.X - headLen * Math.Cos(angle - headAngle), end.Y - headLen * Math.Sin(angle - headAngle));
            Point p2 = new(end.X - headLen * Math.Cos(angle + headAngle), end.Y - headLen * Math.Sin(angle + headAngle));
            pts.Add(p1);
            pts.Add(end);
            pts.Add(p2);
        }

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            _start = pos;
            _arrow = new Polyline
            {
                Stroke = ctx.GetBrush(),
                StrokeThickness = ctx.GetStrokeWidth(),
                StrokeJoin = PenLineJoin.Round,
                StrokeLineCap = PenLineCap.Round,
                Points = new AvaloniaList<Point> { pos }
            };
            ctx.Canvas.Children.Add(_arrow);
            return true;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_arrow == null) return;
            var pts = new AvaloniaList<Point> { _start, pos };
            AppendArrowHead(pts, _start, pos, ctx.GetStrokeWidth());
            _arrow.Points = pts;
            _arrow.InvalidateMeasure();
            _arrow.InvalidateVisual();
        }

        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_arrow == null) return;
            var arrow = _arrow;
            _arrow = null;
            if (arrow.Points.Count > 1)
            {
                arrow.Tag = ShapeType.StatusArrow;
                ctx.CommitShape(arrow);
            }
            else ctx.Canvas.Children.Remove(arrow);
        }

        public void Cancel(ShapeToolContext ctx)
        {
            if (_arrow != null) { ctx.Canvas.Children.Remove(_arrow); _arrow = null; }
        }
    }

    /// <summary>З'єднувач (лінія з точками на кінцях).</summary>
    public sealed class ConnectorTool : IShapeTool
    {
        private Canvas? _container;
        private Line? _line;
        private Ellipse? _endDot;
        private Point _start;
        public bool IsDrawing => _container != null;

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            _start = pos;
            _container = new Canvas();
            _line = new Line
            {
                Stroke = ctx.GetBrush(),
                StrokeThickness = ctx.GetStrokeWidth(),
                StartPoint = pos,
                EndPoint = pos
            };
            var startDot = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = ctx.GetBrush(),
                Stroke = Brushes.White,
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(startDot, pos.X - 6);
            Canvas.SetTop(startDot, pos.Y - 6);

            _endDot = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = ctx.GetBrush(),
                Stroke = Brushes.White,
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(_endDot, pos.X - 6);
            Canvas.SetTop(_endDot, pos.Y - 6);

            _container.Children.Add(_line);
            _container.Children.Add(startDot);
            _container.Children.Add(_endDot);
            ctx.Canvas.Children.Add(_container);
            return true;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_line == null || _endDot == null) return;
            _line.EndPoint = pos;
            Canvas.SetLeft(_endDot, pos.X - 6);
            Canvas.SetTop(_endDot, pos.Y - 6);
            _line.InvalidateMeasure();
            _line.InvalidateVisual();
        }

        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_container == null) return;
            var c = _container;
            _container = null;
            _line = null;
            _endDot = null;
            double dist = Math.Sqrt(Math.Pow(pos.X - _start.X, 2) + Math.Pow(pos.Y - _start.Y, 2));
            if (dist <= 3) ctx.Canvas.Children.Remove(c);
            else ctx.CommitShape(c);
        }

        public void Cancel(ShapeToolContext ctx)
        {
            if (_container != null) { ctx.Canvas.Children.Remove(_container); _container = null; _line = null; _endDot = null; }
        }
    }

    /// <summary>Вільне малювання: олівець або напівпрозорий маркер.</summary>
    public sealed class FreehandTool : IShapeTool
    {
        private readonly bool _isHighlighter;
        private Polyline? _polyline;
        private readonly List<Point> _points = new();
        public bool IsDrawing => _polyline != null;

        public FreehandTool(bool isHighlighter) => _isHighlighter = isHighlighter;

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            double w = ctx.GetStrokeWidth();
            double th = _isHighlighter ? 16 * w / 3.0 : w;
            _polyline = new Polyline
            {
                Stroke = ctx.GetBrush(),
                StrokeThickness = th,
                StrokeJoin = PenLineJoin.Round,
                StrokeLineCap = PenLineCap.Round,
                Opacity = _isHighlighter ? 0.4 : 1.0,
                Tag = _isHighlighter ? ShapeType.Highlighter : ShapeType.Pencil
            };
            _points.Clear();
            _points.Add(pos);
            _polyline.Points = new AvaloniaList<Point>(_points);
            ctx.Canvas.Children.Add(_polyline);
            return true;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_polyline == null) return;
            if (_points.Count > 0)
            {
                var last = _points[^1];
                double dx = pos.X - last.X, dy = pos.Y - last.Y;
                if (dx * dx + dy * dy < 4.0) return;
            }
            _points.Add(pos);
            _polyline.Points = new AvaloniaList<Point>(_points);
            _polyline.InvalidateMeasure();
            _polyline.InvalidateVisual();
        }

        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_polyline == null) return;
            var poly = _polyline;
            _polyline = null;
            if (_points.Count == 0)
            {
                ctx.Canvas.Children.Remove(poly);
                return;
            }
            if (_points.Count == 1) _points.Add(new Point(pos.X + 0.1, pos.Y + 0.1));
            else if (_points[^1] != pos) _points.Add(pos);

            poly.Points = new AvaloniaList<Point>(_points);
            poly.InvalidateMeasure();
            poly.InvalidateVisual();
            ctx.CommitShape(poly);
        }

        public void Cancel(ShapeToolContext ctx)
        {
            if (_polyline != null) { ctx.Canvas.Children.Remove(_polyline); _polyline = null; }
            _points.Clear();
        }
    }

    /// <summary>Інструмент прямокутної області ефекту: розмиття, пікселізація або прожектор.</summary>
    public sealed class RegionEffectTool : IShapeTool
    {
        public enum Kind { Blur, Pixelate, Spotlight }
        private readonly Kind _kind;
        private Rectangle? _preview;
        private Point _start;
        public bool IsDrawing => _preview != null;

        public RegionEffectTool(Kind kind) => _kind = kind;

        public bool OnPointerPressed(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            _start = pos;
            _preview = new Rectangle
            {
                Stroke = Brushes.DarkGray,
                StrokeDashArray = new AvaloniaList<double> { 4, 2 },
                StrokeThickness = 2,
                Fill = new SolidColorBrush(Color.FromArgb(50, 0, 0, 0)),
                Width = 1,
                Height = 1
            };
            Canvas.SetLeft(_preview, pos.X);
            Canvas.SetTop(_preview, pos.Y);
            ctx.Canvas.Children.Add(_preview);
            return true;
        }

        public void OnPointerMoved(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_preview == null) return;
            double x = Math.Min(pos.X, _start.X), y = Math.Min(pos.Y, _start.Y);
            _preview.Width = Math.Max(1, Math.Max(pos.X, _start.X) - x);
            _preview.Height = Math.Max(1, Math.Max(pos.Y, _start.Y) - y);
            Canvas.SetLeft(_preview, x);
            Canvas.SetTop(_preview, y);
            _preview.InvalidateMeasure();
            _preview.InvalidateVisual();
        }

        public void OnPointerReleased(ShapeToolContext ctx, Point pos, KeyModifiers modifiers)
        {
            if (_preview == null) return;
            var rect = new Rect(Canvas.GetLeft(_preview), Canvas.GetTop(_preview), _preview.Width, _preview.Height);
            ctx.Canvas.Children.Remove(_preview);
            _preview = null;
            if (rect.Width <= 5 || rect.Height <= 5) return;

            switch (_kind)
            {
                case Kind.Blur: ctx.ApplyBlur(rect); break;
                case Kind.Pixelate: ctx.ApplyPixelate(rect); break;
                case Kind.Spotlight: ctx.AddSpotlight(rect); break;
            }
        }

        public void Cancel(ShapeToolContext ctx)
        {
            if (_preview != null) { ctx.Canvas.Children.Remove(_preview); _preview = null; }
        }
    }
}
