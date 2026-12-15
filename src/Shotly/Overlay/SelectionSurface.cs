using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Shotly.Capture;
using Shotly.Core;
using Shotly.UI;
using Shotly.Localization;

namespace Shotly.Overlay;

/// <summary>
/// Отрисовка оверлея одного монитора: замороженный кадр, затемнение вокруг выделения,
/// рамка, размер в пикселях и подсказка. Всё рисуется в одном OnRender, без дерева элементов,
/// поэтому перерисовка на каждое движение мыши дешёвая.
/// </summary>
public sealed class SelectionSurface : FrameworkElement
{
    // Цвета палитры Ember (брендбук): рамка Ember, плашки Coal, затемнение тёплым «углём», а не чистым чёрным.
    private static readonly Brush DimBrush = Brand.Solid(Brand.Coal, 0x80);                 // ~50%
    private static readonly Brush PillBrush = Brand.Solid(Brand.Coal, 0xEB);
    private static readonly Pen PillPen = Frozen(new Pen(Brand.Solid(Colors.White, 0x1F), 1));
    private static readonly Brush TextBrush = Brand.TextBrush;
    private static readonly Brush QuietTextBrush = Brand.Solid(Brand.Text, 0xD0);
    private static readonly Brush KeyBrush = Brand.AmberBrush;
    private static readonly Pen AccentPen = Frozen(new Pen(Brand.EmberBrush, 2));
    private static readonly Pen CrosshairPen = Frozen(new Pen(Brand.Solid(Brand.Cream, 0x80), 1)
    {
        DashStyle = DashStyles.Dash,
    });
    private static readonly Brush HandleBrush = Brand.Solid(Brand.Cream);
    private static readonly Pen HandlePen = Frozen(new Pen(Brand.Solid(Brand.Coal), 0.6));

    /// <summary>Сила вспышки готового выделения: 1 — только что выделили, 0 — обычный вид.</summary>
    public static readonly DependencyProperty PulseProperty = DependencyProperty.Register(
        nameof(Pulse), typeof(double), typeof(SelectionSurface),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly CaptureSession _session;
    private readonly MonitorInfo _monitor;
    private readonly BitmapSource _background;

    public SelectionSurface(CaptureSession session, MonitorInfo monitor, BitmapSource background)
    {
        _session = session;
        _monitor = monitor;
        _background = background;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
    }

    public double Pulse
    {
        get => (double)GetValue(PulseProperty);
        set => SetValue(PulseProperty, value);
    }

    /// <summary>
    /// Короткая вспышка выделения: светлая заливка и толстая рамка Ember → Amber, которые за полсекунды
    /// возвращаются к обычному виду. Особенно нужна при клике «весь монитор»: без неё не видно, что снимок готов.
    /// </summary>
    public void PlayPulse()
    {
        BeginAnimation(PulseProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(520))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });
    }

    /// <summary>Физические пиксели рабочего стола → DIP этого окна. Масштаб считаем из фактического размера окна.</summary>
    public Rect ToLocal(PxRect r)
    {
        double sx = _monitor.Bounds.Width / Math.Max(1, ActualWidth);
        double sy = _monitor.Bounds.Height / Math.Max(1, ActualHeight);
        return new Rect((r.X - _monitor.Bounds.X) / sx, (r.Y - _monitor.Bounds.Y) / sy, r.Width / sx, r.Height / sy);
    }

    private Point ToLocal(int x, int y)
    {
        var r = ToLocal(new PxRect(x, y, 0, 0));
        return new Point(r.X, r.Y);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0)
            return;

        var full = new Rect(0, 0, w, h);
        dc.DrawImage(_background, full);

        PxRect? selection = _session.Selection is { IsEmpty: false } s ? s : null;
        // Пока выделения нет, «дырка» в затемнении — под окном, которое снимет клик.
        PxRect? hover = selection is null && _session.Hover is { IsEmpty: false } hv ? hv : null;
        var lit = selection ?? hover;
        var visible = lit is { } l ? l.Intersect(_monitor.Bounds) : default;

        // Затемнение с «дыркой» под выделение.
        var dim = new GeometryGroup { FillRule = FillRule.EvenOdd };
        dim.Children.Add(new RectangleGeometry(full));
        if (!visible.IsEmpty)
            dim.Children.Add(new RectangleGeometry(ToLocal(visible)));
        dc.DrawGeometry(DimBrush, null, dim);

        if (selection is { } sel)
        {
            var local = ToLocal(sel);
            DrawFrame(dc, sel, local, Pulse);

            if (_session.Editor is { } editor && !visible.IsEmpty)
                DrawAnnotations(dc, editor, visible);

            if (_session.CloseArmed && Monitors.FromPoint(_session.Snapshot.Monitors, sel.X, sel.Y) == _monitor)
                DrawCloseHint(dc, w);

            // Размер подписываем только на мониторе с левым верхним углом выделения; в режиме правки он не нужен.
            if ((_session.State != SelectionState.Editing || _session.IsAdjustingFrame)
                && Monitors.FromPoint(_session.Snapshot.Monitors, sel.X, sel.Y) == _monitor)
                DrawSizeLabel(dc, local, sel);

            bool showHandles = _session.IsAdjustingFrame
                || _session.State is SelectionState.Selected or SelectionState.Moving or SelectionState.Resizing;
            if (showHandles)
                DrawFrameHandles(dc, FrameBounds(sel, local, AccentPen.Thickness / 2 + 2 * Pulse));
        }
        else
        {
            if (hover is { } hw && !visible.IsEmpty)
            {
                var local = ToLocal(hw);
                DrawFrame(dc, hw, local, 0);
                if (Monitors.FromPoint(_session.Snapshot.Monitors, hw.X, hw.Y) == _monitor)
                    DrawSizeLabel(dc, local, hw);
            }

            if (_monitor.Bounds.Contains(_session.Cursor.X, _session.Cursor.Y))
            {
                DrawCrosshair(dc, w, h);
                DrawHint(dc, w);
            }
        }

        if (_session.IsPickingColor && _monitor.Bounds.Contains(_session.Cursor.X, _session.Cursor.Y))
        {
            DrawCrosshair(dc, w, h);
            DrawColorPreview(dc, w, h);
        }
    }

    /// <summary>
    /// Рамка рисуется снаружи выделения и не перекрывает пиксели, которые попадут в снимок.
    /// Но если снаружи нет экрана (выделение по краю монитора, клик «весь монитор»), эта сторона
    /// ушла бы за край и рамки не было бы видно совсем — такие стороны рисуем внутри.
    /// </summary>
    private void DrawFrame(DrawingContext dc, PxRect sel, Rect local, double pulse)
    {
        var pen = pulse > 0.001
            ? new Pen(FrameBrush(local), AccentPen.Thickness + 4 * pulse)
            : AccentPen;
        var frame = FrameBounds(sel, local, pen.Thickness / 2);

        if (pulse > 0.001)
            dc.DrawRectangle(Brand.Solid(Brand.Cream, (byte)Math.Round(0x52 * pulse)), null, local);
        if (frame.Width > 0 && frame.Height > 0)
            dc.DrawRectangle(null, pen, frame);
    }

    /// <summary>Линия рамки в DIP: снаружи выделения, а у края экрана — внутри.</summary>
    private Rect FrameBounds(PxRect sel, Rect local, double half)
    {
        int midX = sel.X + sel.Width / 2, midY = sel.Y + sel.Height / 2;
        double left = OnScreen(sel.X - 1, midY) ? local.Left - half : local.Left + half;
        double right = OnScreen(sel.Right, midY) ? local.Right + half : local.Right - half;
        double top = OnScreen(midX, sel.Y - 1) ? local.Top - half : local.Top + half;
        double bottom = OnScreen(midX, sel.Bottom) ? local.Bottom + half : local.Bottom - half;
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private bool OnScreen(int x, int y)
    {
        foreach (var m in _session.Snapshot.Monitors)
            if (m.Bounds.Contains(x, y))
                return true;
        return false;
    }

    /// <summary>Градиент знака Orbit по высоте выделения: Ember сверху, Amber снизу.</summary>
    private static Brush FrameBrush(Rect local)
    {
        var brush = new LinearGradientBrush(Brand.Ember, Brand.Amber, new Point(0, local.Top), new Point(0, local.Bottom))
        {
            MappingMode = BrushMappingMode.Absolute,
        };
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Аннотации хранятся в физических пикселях; переводим их в DIP этого окна одной матрицей
    /// и обрезаем по видимой на этом мониторе части выделения.
    /// </summary>
    private void DrawAnnotations(DrawingContext dc, Shotly.Editor.EditorState editor, PxRect visible)
    {
        double sx = _monitor.Bounds.Width / Math.Max(1, ActualWidth);
        double sy = _monitor.Bounds.Height / Math.Max(1, ActualHeight);
        dc.PushClip(new RectangleGeometry(ToLocal(visible)));
        dc.PushTransform(new MatrixTransform(1 / sx, 0, 0, 1 / sy, -_monitor.Bounds.X / sx, -_monitor.Bounds.Y / sy));
        foreach (var a in editor.Visible)
            a.Render(dc);
        dc.Pop();
        dc.Pop();
    }

    /// <summary>Восемь ручек изменения размера: маленькие квадраты ровно на линии рамки.</summary>
    private static void DrawFrameHandles(DrawingContext dc, Rect frame)
    {
        const double size = 5, half = size / 2;
        double midX = frame.Left + frame.Width / 2, midY = frame.Top + frame.Height / 2;
        var points = new[]
        {
            new Point(frame.Left, frame.Top),
            new Point(midX, frame.Top),
            new Point(frame.Right, frame.Top),
            new Point(frame.Right, midY),
            new Point(frame.Right, frame.Bottom),
            new Point(midX, frame.Bottom),
            new Point(frame.Left, frame.Bottom),
            new Point(frame.Left, midY),
        };
        foreach (var p in points)
            dc.DrawRectangle(HandleBrush, HandlePen, new Rect(p.X - half, p.Y - half, size, size));
    }

    private void DrawSizeLabel(DrawingContext dc, Rect local, PxRect sel)
    {
        var text = Text($"{sel.Width} × {sel.Height}", 12, TextBrush, Brand.TextFaceSemiBold);
        // Выделение уже в буфере обмена — говорим об этом прямо в подписи размера.
        var copied = _session.CopiedSelection == sel ? Text(L.SizeCopied, 12, KeyBrush, Brand.TextFaceSemiBold) : null;
        double textWidth = text.WidthIncludingTrailingWhitespace + (copied?.WidthIncludingTrailingWhitespace ?? 0);
        var pill = new Size(textWidth + 18, text.Height + 8);

        double x = Math.Clamp(local.X, 4, Math.Max(4, ActualWidth - pill.Width - 4));
        double y = local.Y - pill.Height - 6;
        if (y < 4)
            y = local.Y + 6; // нет места сверху — рисуем внутри выделения

        dc.DrawRoundedRectangle(PillBrush, PillPen, new Rect(new Point(x, y), pill), 7, 7);
        dc.DrawText(text, new Point(x + 9, y + 4));
        if (copied is not null)
            dc.DrawText(copied, new Point(x + 9 + text.WidthIncludingTrailingWhitespace, y + 4));
    }

    /// <summary>Пипетка: у курсора образец цвета пикселя и его HEX.</summary>
    private void DrawColorPreview(DrawingContext dc, double w, double h)
    {
        var color = _session.HoverColor;
        var hex = Text($"#{color.R:X2}{color.G:X2}{color.B:X2}", 12, TextBrush, Brand.TextFaceSemiBold);
        const double pad = 8, swatch = 18, gap = 8, offset = 16;
        double width = pad + swatch + gap + hex.WidthIncludingTrailingWhitespace + pad;
        double height = Math.Max(swatch, hex.Height) + 2 * pad;

        var p = ToLocal(_session.Cursor.X, _session.Cursor.Y);
        double x = p.X + offset, y = p.Y + offset;
        if (x + width > w - 4)
            x = p.X - offset - width;
        if (y + height > h - 4)
            y = p.Y - offset - height;
        x = Math.Clamp(x, 4, Math.Max(4, w - width - 4));
        y = Math.Clamp(y, 4, Math.Max(4, h - height - 4));

        dc.DrawRoundedRectangle(PillBrush, PillPen, new Rect(x, y, width, height), 8, 8);
        dc.DrawRoundedRectangle(Brand.Solid(color), PillPen,
            new Rect(x + pad, y + (height - swatch) / 2, swatch, swatch), 4, 4);
        dc.DrawText(hex, new Point(x + pad + swatch + gap, y + (height - hex.Height) / 2));
    }

    /// <summary>Подсказка после первого Esc при правках: что второй Esc закроет снимок без сохранения.</summary>
    private void DrawCloseHint(DrawingContext dc, double w)
    {
        const double padX = 16, padY = 10;
        var (texts, textWidth, textHeight) = Segments(L.HintCloseAgain, 14, TextBrush);
        var pill = new Size(textWidth + 2 * padX, textHeight + 2 * padY);
        var origin = new Point(Math.Round((w - pill.Width) / 2), 24);
        dc.DrawRoundedRectangle(PillBrush, AccentPen, new Rect(origin, pill), pill.Height / 2, pill.Height / 2);
        double x = origin.X + padX;
        foreach (var t in texts)
        {
            dc.DrawText(t, new Point(x, origin.Y + padY));
            x += t.WidthIncludingTrailingWhitespace;
        }
    }

    private void DrawCrosshair(DrawingContext dc, double w, double h)
    {
        var p = ToLocal(_session.Cursor.X, _session.Cursor.Y);
        dc.DrawLine(CrosshairPen, new Point(0, p.Y + 0.5), new Point(w, p.Y + 0.5));
        dc.DrawLine(CrosshairPen, new Point(p.X + 0.5, 0), new Point(p.X + 0.5, h));
    }

    /// <summary>Подсказка сверху: знак Shotly, действие и клавиши (клавиши выделены янтарным).</summary>
    private void DrawHint(DrawingContext dc, double w)
    {
        const double markSize = 20, gap = 10, padX = 14, padY = 9;
        var (texts, textWidth, textHeight) = Segments(L.HintSelect, 13, QuietTextBrush);

        var pill = new Size(padX + markSize + gap + textWidth + padX, Math.Max(markSize, textHeight) + 2 * padY);
        var origin = new Point(Math.Round((w - pill.Width) / 2), 24);
        dc.DrawRoundedRectangle(PillBrush, PillPen, new Rect(origin, pill), pill.Height / 2, pill.Height / 2);
        dc.DrawImage(Brand.Mark, new Rect(origin.X + padX, origin.Y + (pill.Height - markSize) / 2, markSize, markSize));

        double x = origin.X + padX + markSize + gap;
        double y = origin.Y + (pill.Height - textHeight) / 2;
        foreach (var t in texts)
        {
            dc.DrawText(t, new Point(x, y));
            x += t.WidthIncludingTrailingWhitespace;
        }
    }

    /// <summary>
    /// Подсказка из перевода: клавиши в нём отмечены звёздочками (*Esc*) и рисуются янтарным полужирным.
    /// Так порядок слов в каждом языке свой, а выделение клавиш остаётся.
    /// </summary>
    private (FormattedText[] Texts, double Width, double Height) Segments(string markup, double size, Brush brush)
    {
        var parts = markup.Split('*');
        var texts = new System.Collections.Generic.List<FormattedText>();
        double width = 0, height = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0)
                continue;
            bool key = i % 2 == 1;
            var t = Text(parts[i], size, key ? KeyBrush : brush, key ? Brand.TextFaceSemiBold : Brand.TextFace);
            texts.Add(t);
            width += t.WidthIncludingTrailingWhitespace;
            height = Math.Max(height, t.Height);
        }
        return (texts.ToArray(), width, height);
    }

    private FormattedText Text(string value, double size, Brush brush, Typeface face) =>
        new(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
