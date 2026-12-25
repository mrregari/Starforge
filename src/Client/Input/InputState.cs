using Brutal.GlfwApi;
using GameShared.Components;

namespace Starforge.Client;

/// <summary>Собирает ввод GLFW и разделяет управление камерой, редактором и кораблём.</summary>
public sealed class InputState
{
    private readonly HashSet<GlfwKey> _heldKeys = [];

    private bool _hasCursor;
    private bool _hasCursorPosition;
    private bool _hasAimCursorPosition;
    private bool _cursorPositionChanged;
    private bool _ignoreNextCursorPosition;
    private double _lastCursorX;
    private double _lastCursorY;
    private double _aimCursorX;
    private double _aimCursorY;

    public bool HasCursorPosition => _hasCursorPosition;
    public (float X, float Y) CursorPosition => ((float)_lastCursorX, (float)_lastCursorY);

    /// <summary>Текущая позиция курсора; до первого GLFW-события возвращается центр окна.</summary>
    public (float X, float Y) GetCursorPosition(float viewportWidth, float viewportHeight) =>
        _hasCursorPosition
            ? CursorPosition
            : (viewportWidth * 0.5f, viewportHeight * 0.5f);

    /// <summary>
    /// Позиция прицела, изменяемая только обычными событиями движения мыши.
    /// Служебный warp GLFW при смене режима указателя эту позицию не меняет.
    /// </summary>
    public (float X, float Y) GetAimCursorPosition(float viewportWidth, float viewportHeight) =>
        _hasAimCursorPosition
            ? ((float)_aimCursorX, (float)_aimCursorY)
            : (viewportWidth * 0.5f, viewportHeight * 0.5f);

    /// <summary>Возвращает true один раз после фактического перемещения экранного указателя.</summary>
    public bool ConsumeCursorPositionChanged()
    {
        bool changed = _cursorPositionChanged;
        _cursorPositionChanged = false;
        return changed;
    }
    private float _mouseDeltaX;
    private float _mouseDeltaY;
    private float _scrollDelta;

    private bool _rightMouseDown;
    private bool _leftMouseDown;
    private bool _placeClicked;
    private bool _placeConnectedGroup;
    private bool _placeAddToSelection;
    private bool _selectClicked;
    private bool _selectConnectedGroup;
    private bool _addToSelection;
    private bool _removeSelection;
    private bool _copySelection;
    private bool _pasteSelection;
    private bool _undoBuilderEdit;
    private bool _redoBuilderEdit;
    private int _blockSelection;
    private bool _toggleInspect;
    private bool _toggleMode;
    private bool _fire;
    private bool _mineAsteroid;
    private bool _transferCargoToStation;
    private bool _repairShipAtStation;
    private bool _toggleDebugArena;
    private bool _toggleDebugTelemetry;
    private bool _toggleDeveloperConsole;
    private bool _cancelAction;

    public void OnKey(GlfwKey key, GlfwKeyAction action)
    {
        if (action == GlfwKeyAction.Press)
        {
            _heldKeys.Add(key);

            if (key == GlfwKey.Escape)
                _cancelAction = true;
            else if (key == GlfwKey.B)
                _toggleMode = true;
            else if (key == GlfwKey.R)
                _toggleInspect = true;
            else if (key == GlfwKey.F)
                _fire = true;
            else if (key == GlfwKey.E)
                _mineAsteroid = true;
            else if (key == GlfwKey.G)
                _transferCargoToStation = true;
            else if (key == GlfwKey.H)
                _repairShipAtStation = true;
            else if (key == GlfwKey.F2)
                _toggleDeveloperConsole = true;
            else if (key == GlfwKey.F3)
                _toggleDebugArena = true;
            else if (key == GlfwKey.F4)
                _toggleDebugTelemetry = true;
            else if (key == GlfwKey.Delete)
                _removeSelection = true;
            else if (IsControlDown() && key == GlfwKey.C)
                _copySelection = true;
            else if (IsControlDown() && key == GlfwKey.V)
                _pasteSelection = true;
            else if (IsControlDown() && key == GlfwKey.Z)
                _undoBuilderEdit = true;
            else if (IsControlDown() && key == GlfwKey.Y)
                _redoBuilderEdit = true;

            if (key >= GlfwKey.Number1 && key <= GlfwKey.Number9)
                _blockSelection = key - GlfwKey.Number0;
        }
        else if (action == GlfwKeyAction.Release)
        {
            _heldKeys.Remove(key);
        }
    }

    public void OnMouseButton(GlfwMouseButton button, GlfwButtonAction action)
    {
        bool pressed = action == GlfwButtonAction.Press;

        if (button == GlfwMouseButton.Left)
            _leftMouseDown = pressed;

        if (button == GlfwMouseButton.Right)
        {
            // ПКМ больше не переключает flight camera: gameplay mouselook is always active.
            // В Builder эта кнопка по-прежнему включает орбитальное вращение камеры.
            _rightMouseDown = pressed;
            return;
        }

        if (!pressed)
            return;

        if (button == GlfwMouseButton.Left)
        {
            _placeClicked = true;
            // Модификаторы фиксируются в момент клика, как и для средней кнопки.
            _placeConnectedGroup = IsShiftDown();
            _placeAddToSelection = IsControlDown();
        }
        else if (button == GlfwMouseButton.Middle)
        {
            _selectClicked = true;
            // Фиксируем модификаторы в момент клика: пользователь может отпустить
            // клавишу до того, как игровой цикл обработает событие.
            _selectConnectedGroup = IsShiftDown();
            _addToSelection = IsControlDown();
        }
    }

    public void OnScroll(double verticalOffset)
    {
        if (double.IsFinite(verticalOffset))
            _scrollDelta += (float)Math.Clamp(verticalOffset, -20d, 20d);
    }

    public void OnCursorPos(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return;

        if (_ignoreNextCursorPosition)
        {
            // При выходе из GLFW disabled-mode оконная система может переставить указатель.
            // Это событие не должно превращаться в скачок камеры.
            _ignoreNextCursorPosition = false;
            _lastCursorX = x;
            _lastCursorY = y;
            _hasCursor = true;
            _hasCursorPosition = true;
            return;
        }

        if (!_hasCursorPosition || x != _lastCursorX || y != _lastCursorY)
            _cursorPositionChanged = true;

        _aimCursorX = x;
        _aimCursorY = y;
        _hasAimCursorPosition = true;

        if (_hasCursor)
        {
            _mouseDeltaX += (float)(x - _lastCursorX);
            _mouseDeltaY += (float)(y - _lastCursorY);
        }

        _lastCursorX = x;
        _lastCursorY = y;
        _hasCursor = true;
        _hasCursorPosition = true;
    }

    /// <summary>
    /// Собирает только команды перемещения и крена.
    /// Направление носа задаётся мышью и обрабатывается отдельным автопилотом наведения.
    /// </summary>
    public ShipControlState GetShipControlState()
    {
        float throttle = Axis(GlfwKey.W, GlfwKey.S);
        float strafe = Axis(GlfwKey.D, GlfwKey.A);
        float roll = Axis(GlfwKey.Z, GlfwKey.X);

        return new ShipControlState(
            Throttle: throttle,
            Pitch: 0f,
            Yaw: 0f,
            Roll: roll,
            Strafe: strafe,
            Vertical: 0f,
            Brake: 0f);
    }

    private float Axis(
        GlfwKey positive,
        GlfwKey negative,
        GlfwKey? alternatePositive = null,
        GlfwKey? alternateNegative = null)
    {
        bool positiveDown = _heldKeys.Contains(positive)
            || (alternatePositive.HasValue && _heldKeys.Contains(alternatePositive.Value));
        bool negativeDown = _heldKeys.Contains(negative)
            || (alternateNegative.HasValue && _heldKeys.Contains(alternateNegative.Value));

        return (positiveDown ? 1f : 0f) - (negativeDown ? 1f : 0f);
    }

    private bool IsControlDown() =>
        _heldKeys.Contains(GlfwKey.LeftControl) || _heldKeys.Contains(GlfwKey.RightControl);

    private bool IsShiftDown() =>
        _heldKeys.Contains(GlfwKey.LeftShift) || _heldKeys.Contains(GlfwKey.RightShift);

    /// <summary>Возвращает смещение мыши независимо от кнопок (для захваченного игрового курсора).</summary>
    public (float X, float Y) ConsumeLookDelta()
    {
        var delta = (_mouseDeltaX, _mouseDeltaY);
        _mouseDeltaX = 0f;
        _mouseDeltaY = 0f;
        return delta;
    }

    /// <summary>Отбрасывает смещение, когда мышь занята интерфейсом или другим режимом ввода.</summary>
    public void DiscardMouseDelta()
    {
        _mouseDeltaX = 0f;
        _mouseDeltaY = 0f;
    }

    /// <summary>Сбрасывает накопленное смещение после переключения режима курсора.</summary>
    public void ResetCursorDelta(bool ignoreNextCursorPosition = false)
    {
        _mouseDeltaX = 0f;
        _mouseDeltaY = 0f;
        _cursorPositionChanged = false;
        _hasCursor = false;
        _ignoreNextCursorPosition = ignoreNextCursorPosition;
    }

    /// <summary>Возвращает смещение мыши только во время удержания ПКМ.</summary>
    public (float X, float Y) ConsumeOrbitDelta()
    {
        var delta = _rightMouseDown ? (_mouseDeltaX, _mouseDeltaY) : (0f, 0f);
        _mouseDeltaX = 0f;
        _mouseDeltaY = 0f;
        return delta;
    }

    public float ConsumeZoomDelta()
    {
        float result = _scrollDelta;
        _scrollDelta = 0f;
        return result;
    }

    public bool ConsumePlaceClick(out bool selectConnectedGroup, out bool addToSelection)
    {
        bool result = _placeClicked;
        selectConnectedGroup = result && _placeConnectedGroup;
        addToSelection = result && _placeAddToSelection;
        _placeClicked = false;
        _placeConnectedGroup = false;
        _placeAddToSelection = false;
        return result;
    }

    public bool ConsumeSelectClick(out bool selectConnectedGroup, out bool addToSelection)
    {
        bool result = _selectClicked;
        selectConnectedGroup = result && _selectConnectedGroup;
        addToSelection = result && _addToSelection;
        _selectClicked = false;
        _selectConnectedGroup = false;
        _addToSelection = false;
        return result;
    }

    public bool ConsumeRemoveClick()
    {
        bool result = _removeSelection;
        _removeSelection = false;
        return result;
    }

    public bool ConsumeCopySelection()
    {
        bool result = _copySelection;
        _copySelection = false;
        return result;
    }

    public bool ConsumePasteSelection()
    {
        bool result = _pasteSelection;
        _pasteSelection = false;
        return result;
    }

    public bool ConsumeUndoBuilderEdit()
    {
        bool result = _undoBuilderEdit;
        _undoBuilderEdit = false;
        return result;
    }

    public bool ConsumeRedoBuilderEdit()
    {
        bool result = _redoBuilderEdit;
        _redoBuilderEdit = false;
        return result;
    }

    public int ConsumeBlockSelection()
    {
        int result = _blockSelection;
        _blockSelection = 0;
        return result;
    }

    public bool ConsumeToggleMode()
    {
        bool result = _toggleMode;
        _toggleMode = false;
        return result;
    }

    public bool ConsumeToggleInspect()
    {
        bool result = _toggleInspect;
        _toggleInspect = false;
        return result;
    }

    public bool ConsumeFire()
    {
        bool result = _fire;
        _fire = false;
        return result;
    }

    public bool ConsumeMineAsteroid()
    {
        bool result = _mineAsteroid;
        _mineAsteroid = false;
        return result;
    }

    public bool ConsumeTransferCargoToStation()
    {
        bool result = _transferCargoToStation;
        _transferCargoToStation = false;
        return result;
    }

    public bool ConsumeRepairShipAtStation()
    {
        bool result = _repairShipAtStation;
        _repairShipAtStation = false;
        return result;
    }

    public bool IsRightMouseDown => _rightMouseDown;
    public bool IsLeftMouseDown => _leftMouseDown;

    public bool ConsumeToggleDebugArena()
    {
        bool result = _toggleDebugArena;
        _toggleDebugArena = false;
        return result;
    }

    public bool ConsumeToggleDebugTelemetry()
    {
        bool result = _toggleDebugTelemetry;
        _toggleDebugTelemetry = false;
        return result;
    }

    public bool ConsumeToggleDeveloperConsole()
    {
        bool result = _toggleDeveloperConsole;
        _toggleDeveloperConsole = false;
        return result;
    }

    public bool ConsumeCancelAction()
    {
        bool result = _cancelAction;
        _cancelAction = false;
        return result;
    }
}


/// <summary>One policy decides whether gameplay or a UI owns the system cursor.</summary>
public static class CursorModePolicy
{
    /// <summary>
    /// Keep a normal pointer in the Builder or whenever a menu/panel/widget needs mouse input.
    /// Only gameplay without mouse-consuming UI captures the pointer for mouselook.
    /// </summary>
    public static bool ShouldUseNormalCursor(bool isBuilderMode, bool uiWantsMouse) =>
        isBuilderMode || uiWantsMouse;
}
