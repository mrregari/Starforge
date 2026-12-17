using System.Numerics;
using Brutal.GlfwApi;
using GameShared.Components;

namespace Starforge.Client;

/// <summary>
/// Собирает события клавиатуры и мыши от GLFW и отдаёт их игровому коду в удобном виде.
/// Это единственное место клиента, которое знает, как называются клавиши GLFW.
/// </summary>
public sealed class InputState
{
    private readonly HashSet<GlfwKey> _heldKeys = [];

    private bool _hasCursor;
    private double _lastCursorX;
    private double _lastCursorY;
    private float _mouseDeltaX;
    private float _mouseDeltaY;

    private bool _removeClicked;
    private bool _placeClicked;
    private int _blockSelection;
    private bool _toggleInspect;
    private bool _fire;

    /// <summary>Вызывается из события OnKey окна.</summary>
    public void OnKey(GlfwKey key, GlfwKeyAction action)
    {
        if (action == GlfwKeyAction.Press)
        {
            _heldKeys.Add(key);

            if (key == GlfwKey.R)
                _toggleInspect = true;
            else if (key == GlfwKey.F)
                _fire = true;

            // Цифры 1-9 выбирают тип блока для установки.
            if (key >= GlfwKey.Number1 && key <= GlfwKey.Number9)
                _blockSelection = key - GlfwKey.Number0;
        }
        else if (action == GlfwKeyAction.Release)
        {
            _heldKeys.Remove(key);
        }
    }

    /// <summary>Вызывается из события OnMouseButton окна.</summary>
    public void OnMouseButton(GlfwMouseButton button, GlfwButtonAction action)
    {
        if (action != GlfwButtonAction.Press)
            return;

        if (button == GlfwMouseButton.Left)
            _removeClicked = true;
        else if (button == GlfwMouseButton.Right)
            _placeClicked = true;
    }

    /// <summary>Вызывается из события OnCursorPos окна. Накапливает смещение мыши с прошлого кадра.</summary>
    public void OnCursorPos(double x, double y)
    {
        // Первое событие даёт только начальную точку, иначе камера резко дёрнется.
        if (_hasCursor)
        {
            _mouseDeltaX += (float)(x - _lastCursorX);
            _mouseDeltaY += (float)(y - _lastCursorY);
        }

        _lastCursorX = x;
        _lastCursorY = y;
        _hasCursor = true;
    }

    /// <summary>Направление движения камеры: X вправо, Y вверх, Z вперёд (как ждёт FreeCamera.Move).</summary>
    public Vector3 GetMoveDirection()
    {
        var direction = Vector3.Zero;
        if (_heldKeys.Contains(GlfwKey.W)) direction.Z += 1f;
        if (_heldKeys.Contains(GlfwKey.S)) direction.Z -= 1f;
        if (_heldKeys.Contains(GlfwKey.D)) direction.X += 1f;
        if (_heldKeys.Contains(GlfwKey.A)) direction.X -= 1f;
        if (_heldKeys.Contains(GlfwKey.Space)) direction.Y += 1f;
        if (_heldKeys.Contains(GlfwKey.LeftShift)) direction.Y -= 1f;
        return direction;
    }

    /// <summary>Состояние осей корабля: I/K — тяга, J/L — рыскание, стрелки — тангаж, Q/E — крен.</summary>
    public ShipControlState GetShipControlState()
    {
        float throttle = Axis(GlfwKey.I, GlfwKey.K);
        float yaw = Axis(GlfwKey.L, GlfwKey.J);
        float pitch = Axis(GlfwKey.Up, GlfwKey.Down);
        float roll = Axis(GlfwKey.E, GlfwKey.Q);
        return new ShipControlState(throttle, pitch, yaw, roll);
    }

    private float Axis(GlfwKey positive, GlfwKey negative) =>
        (_heldKeys.Contains(positive) ? 1f : 0f)
        - (_heldKeys.Contains(negative) ? 1f : 0f);

    /// <summary>Возвращает накопленное смещение мыши и обнуляет его.</summary>
    public (float X, float Y) ConsumeMouseDelta()
    {
        var delta = (_mouseDeltaX, _mouseDeltaY);
        _mouseDeltaX = 0f;
        _mouseDeltaY = 0f;
        return delta;
    }

    /// <summary>true один раз после нажатия левой кнопки мыши (удалить блок).</summary>
    public bool ConsumeRemoveClick()
    {
        bool result = _removeClicked;
        _removeClicked = false;
        return result;
    }

    /// <summary>true один раз после нажатия правой кнопки мыши (поставить блок).</summary>
    public bool ConsumePlaceClick()
    {
        bool result = _placeClicked;
        _placeClicked = false;
        return result;
    }

    /// <summary>Номер блока 1-9, выбранный цифровой клавишей, или 0, если выбора не было.</summary>
    public int ConsumeBlockSelection()
    {
        int result = _blockSelection;
        _blockSelection = 0;
        return result;
    }

    /// <summary>true один раз после нажатия R (включить или выключить вращение корабля для осмотра).</summary>
    public bool ConsumeToggleInspect()
    {
        bool result = _toggleInspect;
        _toggleInspect = false;
        return result;
    }

    /// <summary>true один раз после нажатия F (выстрел: нанести урон блоку под прицелом).</summary>
    public bool ConsumeFire()
    {
        bool result = _fire;
        _fire = false;
        return result;
    }
}
