using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;
using Shotly.Core;
using Shotly.Editor;
using Shotly.Overlay;

namespace Shotly.Capture;

public enum CaptureAction { Copy, Save }

public sealed record CaptureResult(PxRect Region, CaptureAction Action, IReadOnlyList<Annotation> Annotations);

public enum SelectionState { Idle, Dragging, Moving, Resizing, Selected, Editing }

/// <summary>
/// Одна сессия выделения области. Держит общее состояние (в физических пикселях)
/// для всех окон-оверлеев: по одному окну на монитор.
/// </summary>
public sealed class CaptureSession
{
    private const int MinSize = 4; // меньше — считаем кликом, а не выделением

    private readonly List<OverlayWindow> _overlays = new();
    private readonly TaskCompletionSource<CaptureResult?> _tcs = new();
    private (int X, int Y) _anchor;
    private PxRect _moveOrigin;
    private bool _pickingColor;
    private bool _adjustingFrame;
    private bool _frameMoving;
    private int _frameHandle = -1;
    private PxRect _frameOrigin;
    private bool _finished;
    private readonly Func<PxRect, bool>? _copyOnSelect;
    private DispatcherTimer? _nudgeCopy;
    private DispatcherTimer? _escDisarm;

    private readonly IDictionary<string, double>? _editorSizes;
    private readonly WindowFinder _windows;

    /// <param name="copyOnSelect">
    /// Если задано — каждое готовое выделение сразу копируется в буфер обмена (возвращает false, если не вышло).
    /// </param>
    /// <param name="editorSizes">Размеры инструментов из настроек: редактор меняет их на месте.</param>
    public CaptureSession(Snapshot snapshot, Func<PxRect, bool>? copyOnSelect = null, IDictionary<string, double>? editorSizes = null)
    {
        Snapshot = snapshot;
        _copyOnSelect = copyOnSelect;
        _editorSizes = editorSizes;
        // Сразу после снимка и до показа оверлеев: список окон совпадает с кадром и не содержит наших окон.
        _windows = WindowFinder.Collect(snapshot);
    }

    public Snapshot Snapshot { get; }
    public PxRect? Selection { get; private set; }
    public SelectionState State { get; private set; } = SelectionState.Idle;
    public (int X, int Y) Cursor { get; private set; }

    /// <summary>
    /// Что снимет клик без перетаскивания: окно под курсором, а на пустом рабочем столе — весь монитор.
    /// Оверлеи подсвечивают эту область, пока выделения нет. Null — подсветки нет (выделение уже есть).
    /// </summary>
    public PxRect? Hover { get; private set; }

    /// <summary>Редактор: появляется, когда пользователь переходит к правке выделения.</summary>
    public EditorState? Editor { get; private set; }

    /// <summary>Выделение, которое сейчас лежит в буфере обмена (если включено копирование при выделении).</summary>
    public PxRect? CopiedSelection { get; private set; }

    /// <summary>Включена пипетка: следующий клик по экрану возьмёт цвет пикселя.</summary>
    public bool IsPickingColor => _pickingColor;

    /// <summary>Режим рамки в правке: область можно двигать и менять её размер.</summary>
    public bool IsAdjustingFrame => _adjustingFrame;

    /// <summary>Ручка, за которую сейчас тянут рамку (0–7), или −1.</summary>
    public int FrameHandle => _frameHandle;

    /// <summary>Цвет пикселя под курсором в режиме пипетки (для предпросмотра на оверлее).</summary>
    public Color HoverColor { get; private set; }

    /// <summary>Перерисовать все оверлеи.</summary>
    public event Action? Changed;

    /// <summary>Выделение готово (отпустили мышь): оверлеи проигрывают короткую вспышку рамки.</summary>
    public event Action? SelectionCommitted;

    public Task<CaptureResult?> RunAsync()
    {
        try
        {
            Cursor = ScreenCapture.CursorPosition();
            Hover = ClickTarget(Cursor.X, Cursor.Y);
            foreach (var monitor in Snapshot.Monitors)
            {
                var overlay = new OverlayWindow(this, monitor);
                _overlays.Add(overlay);
                overlay.Show();
            }

            // Активируем оверлей под курсором, чтобы он сразу получал клавиатуру (Esc, Enter, стрелки).
            var active = Monitors.FromPoint(Snapshot.Monitors, Cursor.X, Cursor.Y);
            _overlays.FirstOrDefault(o => o.Monitor == active)?.ActivateNow();
        }
        catch
        {
            CloseOverlays();
            throw;
        }

        return _tcs.Task;
    }

    // ---- Мышь (координаты всегда берём из GetCursorPos: они физические и общие для всех мониторов) ----

    public void OnMouseDown()
    {
        var p = ScreenCapture.CursorPosition();
        Cursor = p;

        if (_pickingColor)
        {
            PickColor();
            return;
        }

        if (State == SelectionState.Editing)
        {
            if (_adjustingFrame && Selection is { } frame)
            {
                _frameMoving = false;
                _frameHandle = -1;
                int handle = FrameHandleAt(p.X, p.Y);
                if (handle >= 0)
                {
                    _frameHandle = handle;
                    _frameOrigin = frame;
                }
                else if (frame.Contains(p.X, p.Y))
                {
                    _frameMoving = true;
                    _anchor = p;
                    _moveOrigin = frame;
                }
                Changed?.Invoke();
                return;
            }

            Editor?.Begin(new System.Windows.Point(p.X, p.Y));
            Changed?.Invoke();
            return;
        }

        if (State == SelectionState.Selected && Selection is { } sel)
        {
            int handle = FrameHandleAt(p.X, p.Y);
            if (handle >= 0)
            {
                State = SelectionState.Resizing;
                _frameOrigin = sel;
                _frameHandle = handle;
            }
            else if (sel.Contains(p.X, p.Y))
            {
                State = SelectionState.Moving;
                _anchor = p;
                _moveOrigin = sel;
            }
            else
            {
                // Подсветку оставляем, пока мышь не сдвинулась: отпустят на месте — снимем подсвеченное.
                State = SelectionState.Dragging;
                _anchor = p;
                Hover = ClickTarget(p.X, p.Y);
                Selection = new PxRect(p.X, p.Y, 0, 0);
            }
        }
        else
        {
            // Подсветку оставляем, пока мышь не сдвинулась: отпустят на месте — снимем подсвеченное.
            State = SelectionState.Dragging;
            _anchor = p;
            Hover = ClickTarget(p.X, p.Y);
            Selection = new PxRect(p.X, p.Y, 0, 0);
        }

        Changed?.Invoke();
    }

    /// <param name="shift">Зажат Shift: в редакторе прямая линия кистью, ровный угол стрелки, квадратная рамка.</param>
    public void OnMouseMove(bool shift = false)
    {
        var p = ScreenCapture.CursorPosition();
        if (p == Cursor && State != SelectionState.Dragging)
            return;
        Cursor = p;

        if (_pickingColor)
        {
            HoverColor = Snapshot.PixelAt(p.X, p.Y);
            Changed?.Invoke();
            return;
        }

        if (State == SelectionState.Editing)
        {
            if (_adjustingFrame)
            {
                if (_frameMoving)
                    Selection = ClampToMonitors(_moveOrigin.Offset(p.X - _anchor.X, p.Y - _anchor.Y));
                else if (_frameHandle >= 0)
                    Selection = ResizeFrame(_frameOrigin, _frameHandle, p, shift);
                else
                    return;

                if (Selection is { } frame)
                {
                    Editor?.SetBounds(frame);
                    Changed?.Invoke();
                }
                return;
            }

            if (Editor is { IsDrawing: true } editor)
            {
                editor.Update(new System.Windows.Point(p.X, p.Y), shift);
                Changed?.Invoke();
            }
            return;
        }

        switch (State)
        {
            case SelectionState.Idle:
                Hover = ClickTarget(p.X, p.Y);
                break;
            case SelectionState.Dragging:
                // +1: курсор включает пиксель, на котором стоит.
                var r = PxRect.FromPoints(_anchor.X, _anchor.Y, p.X, p.Y);
                if (Hover is not null && r.Width < MinSize && r.Height < MinSize)
                    break; // дрожание руки при клике — ещё не выделение, подсветка остаётся
                Hover = null;
                Selection = new PxRect(r.X, r.Y, r.Width + 1, r.Height + 1).Intersect(Snapshot.VirtualBounds);
                break;
            case SelectionState.Moving:
                Selection = ClampToMonitors(_moveOrigin.Offset(p.X - _anchor.X, p.Y - _anchor.Y));
                break;
            case SelectionState.Resizing:
                Selection = ResizeFrame(_frameOrigin, _frameHandle, p, shift);
                break;
        }

        Changed?.Invoke();
    }

    /// <summary>Shift нажали или отпустили, не двигая мышь: сразу перестроить фигуру, которая рисуется.</summary>
    public void OnShiftChanged(bool shift)
    {
        if (State == SelectionState.Resizing || (_adjustingFrame && _frameHandle >= 0))
        {
            if (Selection is not null)
            {
                Selection = ResizeFrame(_frameOrigin, _frameHandle, Cursor, shift);
                Changed?.Invoke();
            }
            return;
        }

        if (State != SelectionState.Editing || Editor is not { IsDrawing: true } editor)
            return;
        editor.Update(new System.Windows.Point(Cursor.X, Cursor.Y), shift);
        Changed?.Invoke();
    }

    public void OnMouseUp()
    {
        if (State == SelectionState.Editing)
        {
            if (_adjustingFrame)
            {
                _frameMoving = false;
                _frameHandle = -1;
                if (Selection is { } frame)
                    Editor?.SetBounds(frame);
                Changed?.Invoke();
                return;
            }

            Editor?.End();
            Changed?.Invoke();
            return;
        }

        bool pulse = true;
        if (State == SelectionState.Dragging)
        {
            if (Selection is not { } sel || sel.Width < MinSize || sel.Height < MinSize)
            {
                // Клик без перетаскивания = подсвеченное окно, а на рабочем столе — весь монитор.
                Selection = Hover ?? ClickTarget(_anchor.X, _anchor.Y);
            }

            Hover = null;
            State = SelectionState.Selected;
        }
        else if (State == SelectionState.Moving)
        {
            State = SelectionState.Selected;
            // Простой клик внутри выделения (например, первый из двойного) ничего не меняет — без вспышки.
            pulse = Selection != _moveOrigin;
        }
        else if (State == SelectionState.Resizing)
        {
            State = SelectionState.Selected;
            pulse = Selection != _frameOrigin;
            _frameHandle = -1;
        }
        else
        {
            Changed?.Invoke();
            return;
        }

        Changed?.Invoke();
        CommitSelection(pulse);
    }

    /// <summary>Окно под точкой, а если там только рабочий стол — монитор целиком.</summary>
    private PxRect ClickTarget(int x, int y) =>
        _windows.At(x, y) ?? Monitors.FromPoint(Snapshot.Monitors, x, y).Bounds;

    /// <summary>
    /// Готовое выделение: вспышка рамки, а если включено — сразу копия в буфер обмена.
    /// Копируем после отрисовки вспышки, чтобы отклик появлялся мгновенно даже на 4K.
    /// </summary>
    private void CommitSelection(bool pulse)
    {
        _nudgeCopy?.Stop();
        if (State != SelectionState.Selected || Selection is not { } sel || sel.IsEmpty)
            return;

        if (pulse)
            SelectionCommitted?.Invoke();

        if (_copyOnSelect is null || CopiedSelection == sel)
            return;

        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // За это время выделение могли сдвинуть, начать правку или закрыть снимок.
            if (_finished || State != SelectionState.Selected || Selection != sel)
                return;
            if (_copyOnSelect(sel))
            {
                CopiedSelection = sel;
                Changed?.Invoke();
            }
        }));
    }

    /// <summary>Сдвиг (или изменение размера с Shift) выделения стрелками на 1 пиксель, с Ctrl — на 10.</summary>
    public void Nudge(int dx, int dy, bool resize)
    {
        if (State != SelectionState.Selected || Selection is not { } sel)
            return;

        Selection = resize
            ? new PxRect(sel.X, sel.Y, Math.Max(1, sel.Width + dx), Math.Max(1, sel.Height + dy)).Intersect(Snapshot.VirtualBounds)
            : ClampToMonitors(sel.Offset(dx, dy));
        Changed?.Invoke();

        // Стрелки жмут сериями: копируем, когда выделение перестало двигаться.
        if (_copyOnSelect is not null)
        {
            if (_nudgeCopy is null)
            {
                _nudgeCopy = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                _nudgeCopy.Tick += (_, _) => CommitSelection(pulse: false);
            }
            _nudgeCopy.Stop();
            _nudgeCopy.Start();
        }
    }

    /// <summary>
    /// Не даём сдвинуть выделение в «мёртвую зону» виртуального стола, где нет ни одного монитора
    /// (там BitBlt даёт чёрные пиксели). Если выделение не помещается целиком на один монитор,
    /// ограничиваемся общими границами стола.
    /// </summary>
    private PxRect ClampToMonitors(PxRect r)
    {
        var target = Monitors.FromRect(Snapshot.Monitors, r);
        return r.Width <= target.Bounds.Width && r.Height <= target.Bounds.Height
            ? r.ClampInside(target.Bounds)
            : r.ClampInside(Snapshot.VirtualBounds);
    }

    /// <summary>Перейти от выделения к правке: стрелки, рамки, маркер, текст, пикселизация.</summary>
    public void StartEditing()
    {
        if (State != SelectionState.Selected || Selection is not { } sel)
            return;
        var scale = Monitors.FromRect(Snapshot.Monitors, sel).Scale;
        Editor = new EditorState(Snapshot, sel, scale, _editorSizes);
        State = SelectionState.Editing;
        _adjustingFrame = false;
        _frameMoving = false;
        _frameHandle = -1;
        Changed?.Invoke();
    }

    /// <summary>Любое изменение в редакторе (инструмент, цвет, текст, undo) — перерисовать.</summary>
    public void Edit(Action<EditorState> change)
    {
        if (State != SelectionState.Editing || Editor is null)
            return;
        _pickingColor = false;
        _adjustingFrame = false;
        _frameMoving = false;
        _frameHandle = -1;
        change(Editor);
        Changed?.Invoke();
    }

    /// <summary>Двигать и менять размер области, не выходя из правки.</summary>
    public void ToggleFrameAdjust()
    {
        if (State != SelectionState.Editing || Editor is null)
            return;
        _adjustingFrame = !_adjustingFrame;
        _frameMoving = false;
        _frameHandle = -1;
        if (_adjustingFrame)
        {
            Editor.FinishText();
            _pickingColor = false;
        }
        Changed?.Invoke();
    }

    /// <summary>Выйти из режима рамки, ничего не меняя (Esc).</summary>
    public void CancelFrameAdjust()
    {
        if (!_adjustingFrame)
            return;
        _adjustingFrame = false;
        _frameMoving = false;
        _frameHandle = -1;
        Changed?.Invoke();
    }

    /// <summary>Ручка изменения размера под точкой (0–7) или −1. Ручки есть у готового выделения и в режиме рамки.</summary>
    public int FrameHandleAt(int x, int y)
    {
        bool handles = _adjustingFrame
            || State is SelectionState.Selected or SelectionState.Moving or SelectionState.Resizing;
        if (!handles || Selection is not { } sel)
            return -1;

        int tolerance = (int)Math.Round(8 * Monitors.FromPoint(Snapshot.Monitors, x, y).Scale);
        bool left = Math.Abs(x - sel.X) <= tolerance;
        bool right = Math.Abs(x - sel.Right) <= tolerance;
        bool top = Math.Abs(y - sel.Y) <= tolerance;
        bool bottom = Math.Abs(y - sel.Bottom) <= tolerance;
        bool withinX = x >= sel.X - tolerance && x <= sel.Right + tolerance;
        bool withinY = y >= sel.Y - tolerance && y <= sel.Bottom + tolerance;

        if (left && top) return 0;
        if (right && top) return 2;
        if (right && bottom) return 4;
        if (left && bottom) return 6;
        if (top && withinX) return 1;
        if (right && withinY) return 3;
        if (bottom && withinX) return 5;
        if (left && withinY) return 7;
        return -1;
    }

    /// <summary>Новый прямоугольник при перетаскивании ручки: противоположная сторона остаётся на месте.</summary>
    private PxRect ResizeFrame(PxRect origin, int handle, (int X, int Y) p, bool keepAspect = false)
    {
        if (keepAspect)
            return ResizeFrameProportional(origin, handle, p);

        var bounds = Snapshot.VirtualBounds;
        int x = Math.Clamp(p.X, bounds.X, bounds.Right);
        int y = Math.Clamp(p.Y, bounds.Y, bounds.Bottom);
        int left = origin.X, top = origin.Y, right = origin.Right, bottom = origin.Bottom;

        if (handle is 0 or 6 or 7)
            left = Math.Clamp(x, bounds.X, right - MinSize);
        if (handle is 2 or 3 or 4)
            right = Math.Clamp(x, left + MinSize, bounds.Right);
        if (handle is 0 or 1 or 2)
            top = Math.Clamp(y, bounds.Y, bottom - MinSize);
        if (handle is 4 or 5 or 6)
            bottom = Math.Clamp(y, top + MinSize, bounds.Bottom);

        return PxRect.FromLtrb(left, top, right, bottom);
    }

    /// <summary>Ресайз с Shift: стороны меняются вместе, пропорции рамки сохраняются.</summary>
    private PxRect ResizeFrameProportional(PxRect origin, int handle, (int X, int Y) p)
    {
        var bounds = Snapshot.VirtualBounds;
        double minScale = Math.Max(MinSize / (double)origin.Width, MinSize / (double)origin.Height);
        double scale;

        if (handle is 0 or 2 or 4 or 6)
        {
            int ax = handle is 0 or 6 ? origin.Right : origin.X;
            int ay = handle is 0 or 2 ? origin.Bottom : origin.Y;
            double w = handle is 0 or 6 ? ax - p.X : p.X - ax;
            double h = handle is 0 or 2 ? ay - p.Y : p.Y - ay;
            double sx = w / origin.Width, sy = h / origin.Height;
            scale = Math.Abs(w - origin.Width) >= Math.Abs(h - origin.Height) ? sx : sy;

            double maxW = handle is 0 or 6 ? ax - bounds.X : bounds.Right - ax;
            double maxH = handle is 0 or 2 ? ay - bounds.Y : bounds.Bottom - ay;
            double maxScale = Math.Min(maxW / origin.Width, maxH / origin.Height);
            scale = Math.Clamp(scale, minScale, maxScale);

            int nw = (int)Math.Round(origin.Width * scale), nh = (int)Math.Round(origin.Height * scale);
            int left = handle is 0 or 6 ? ax - nw : ax;
            int top = handle is 0 or 2 ? ay - nh : ay;
            left = Math.Clamp(left, bounds.X, bounds.Right - nw);
            top = Math.Clamp(top, bounds.Y, bounds.Bottom - nh);
            return PxRect.FromLtrb(left, top, left + nw, top + nh);
        }

        if (handle is 3 or 7)
        {
            int ax = handle == 3 ? origin.X : origin.Right;
            double centerY = origin.Y + origin.Height / 2.0;
            double w = handle == 3 ? p.X - ax : ax - p.X;
            double maxW = handle == 3 ? bounds.Right - ax : ax - bounds.X;
            double maxH = 2 * Math.Min(centerY - bounds.Y, bounds.Bottom - centerY);
            double maxScale = Math.Min(maxW / origin.Width, maxH / origin.Height);
            scale = Math.Clamp(w / origin.Width, minScale, maxScale);

            int nw = (int)Math.Round(origin.Width * scale), nh = (int)Math.Round(origin.Height * scale);
            int left = handle == 3 ? ax : ax - nw;
            int top = (int)Math.Round(centerY - nh / 2.0);
            left = Math.Clamp(left, bounds.X, bounds.Right - nw);
            top = Math.Clamp(top, bounds.Y, bounds.Bottom - nh);
            return PxRect.FromLtrb(left, top, left + nw, top + nh);
        }

        int ay2 = handle == 5 ? origin.Y : origin.Bottom;
        double centerX = origin.X + origin.Width / 2.0;
        double hh = handle == 5 ? p.Y - ay2 : ay2 - p.Y;
        double maxH2 = handle == 5 ? bounds.Bottom - ay2 : ay2 - bounds.Y;
        double maxW2 = 2 * Math.Min(centerX - bounds.X, bounds.Right - centerX);
        double maxScale2 = Math.Min(maxH2 / origin.Height, maxW2 / origin.Width);
        scale = Math.Clamp(hh / origin.Height, minScale, maxScale2);

        int nw2 = (int)Math.Round(origin.Width * scale), nh2 = (int)Math.Round(origin.Height * scale);
        int top2 = handle == 5 ? ay2 : ay2 - nh2;
        int left2 = (int)Math.Round(centerX - nw2 / 2.0);
        left2 = Math.Clamp(left2, bounds.X, bounds.Right - nw2);
        top2 = Math.Clamp(top2, bounds.Y, bounds.Bottom - nh2);
        return PxRect.FromLtrb(left2, top2, left2 + nw2, top2 + nh2);
    }

    /// <summary>Пипетка: включить или выключить выбор цвета с экрана.</summary>
    public void ToggleColorPick()
    {
        if (State != SelectionState.Editing || Editor is null)
            return;
        _pickingColor = !_pickingColor;
        if (_pickingColor)
        {
            _adjustingFrame = false;
            _frameMoving = false;
            _frameHandle = -1;
            HoverColor = Snapshot.PixelAt(Cursor.X, Cursor.Y);
        }
        Changed?.Invoke();
    }

    /// <summary>Выйти из пипетки, не меняя цвет (Esc).</summary>
    public void CancelColorPick()
    {
        if (!_pickingColor)
            return;
        _pickingColor = false;
        Changed?.Invoke();
    }

    /// <summary>Клик пипеткой: цвет под курсором применяется к инструменту и копируется в буфер обмена как HEX.</summary>
    private void PickColor()
    {
        if (State != SelectionState.Editing || Editor is null)
            return;
        var color = Snapshot.PixelAt(Cursor.X, Cursor.Y);
        Editor.SetColor(color);
        HoverColor = color;
        _pickingColor = false;
        System.Windows.Clipboard.SetText($"#{color.R:X2}{color.G:X2}{color.B:X2}");
        Changed?.Invoke();
    }

    /// <summary>Правый клик: сбросить выделение, а если его нет — выйти. В режиме правки ничего не делает, чтобы не потерять работу.</summary>
    public void ResetOrCancel()
    {
        if (State == SelectionState.Editing)
        {
            if (_adjustingFrame)
                CancelFrameAdjust();
            return;
        }

        if (State == SelectionState.Resizing)
            return;

        if (State == SelectionState.Selected)
        {
            Selection = null;
            State = SelectionState.Idle;
            Hover = ClickTarget(Cursor.X, Cursor.Y);
            Changed?.Invoke();
        }
        else
        {
            Cancel();
        }
    }

    public void Complete(CaptureAction action)
    {
        if (State is not (SelectionState.Selected or SelectionState.Editing) || Selection is not { } sel || sel.IsEmpty)
            return;
        Editor?.FinishText();
        Finish(new CaptureResult(sel, action, Editor?.Items.ToList() ?? new List<Annotation>()));
    }

    public void Cancel() => Finish(null);

    /// <summary>Esc уже нажат один раз при правках: второй Esc в ближайшие секунды закроет снимок.</summary>
    public bool CloseArmed { get; private set; }

    /// <summary>
    /// Esc в редакторе. Без правок закрывает сразу. С правками первый Esc показывает подсказку,
    /// второй (в течение 2,5 с) закрывает: случайное нажатие не выбросит работу, а закрыть всё равно просто.
    /// </summary>
    public void RequestCloseByEsc()
    {
        if (CloseArmed || Editor is null || Editor.Items.Count == 0)
        {
            Cancel();
            return;
        }

        CloseArmed = true;
        if (_escDisarm is null)
        {
            _escDisarm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _escDisarm.Tick += (_, _) =>
            {
                _escDisarm.Stop();
                CloseArmed = false;
                Changed?.Invoke();
            };
        }
        _escDisarm.Stop();
        _escDisarm.Start();
        Changed?.Invoke();
    }

    private void Finish(CaptureResult? result)
    {
        if (_finished)
            return;
        _finished = true;
        _nudgeCopy?.Stop();
        _escDisarm?.Stop();
        CloseOverlays();
        // Отдаём результат после закрытия окон, чтобы оверлей точно не попал в следующий кадр.
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _tcs.TrySetResult(result)));
    }

    private void CloseOverlays()
    {
        foreach (var o in _overlays)
        {
            try { o.Close(); }
            catch (Exception ex) { Log.Error("Не удалось закрыть оверлей", ex); }
        }
        _overlays.Clear();
        Changed = null;
        SelectionCommitted = null;
    }
}
