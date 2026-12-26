using System.Collections.Generic;
using UnityEngine;

// Разбор касаний «одним пальцем» без привязки к устройству ввода (проверяется
// меню Water Slides/Check Finger Gestures).
//  * Первый палец — РУЛЬ, закреплён за своим касанием до отпускания: второй палец
//    руль не перехватывает, даже если первый отпустили раньше.
//  * Цель руля сдвигается, только когда палец сдвинулся или задержался на экране
//    (SteerHoldDelay): прыжок тапом у края экрана не уводит тело к стенке.
//  * Второй палец: короткий тап — прыжок, удержание или сдвиг — тормоз.
//  * Короткий тап первым пальцем — тоже прыжок.
public class FingerGestures
{
    public struct Finger
    {
        public int Id;
        public Vector2 Position;
    }

    // Столько неподвижный рулящий палец ждёт, прежде чем задать цель, с.
    public const float SteerHoldDelay = 0.1f;
    // Отпустили раньше — тап (прыжок), с.
    public const float SteerTapMaxDuration = 0.22f;
    // У второго пальца граница одна на оба жеста: раньше — прыжок, дальше — тормоз.
    public const float ActionTapMaxDuration = 0.18f;

    const int None = int.MinValue;

    int _steerId = None;
    float _steerDownTime;
    Vector2 _steerDownPos;
    bool _steerMoved;
    float _targetBeforeTouch;

    int _actionId = None;
    float _actionDownTime;
    Vector2 _actionDownPos;
    bool _actionMoved;

    readonly HashSet<int> _known = new();
    readonly HashSet<int> _present = new();

    // Цель руля, −1..1. Клавиатура двигает её же.
    public float Target;
    // Рулящий палец на экране и уже задаёт цель (в воздухе — стрейф).
    public bool Steering { get; private set; }
    public bool Brake { get; private set; }

    // Возвращает true в кадре, когда распознан прыжок.
    public bool Process(List<Finger> fingers, float time, float screenWidth, float spanFraction, float slopPixels)
    {
        bool jump = false;
        float slopSq = slopPixels * slopPixels;
        _present.Clear();
        foreach (var f in fingers)
            _present.Add(f.Id);

        // Отпущенные пальцы.
        if (_steerId != None && !_present.Contains(_steerId))
        {
            if (!_steerMoved && time - _steerDownTime < SteerTapMaxDuration)
            {
                jump = true;
                Target = _targetBeforeTouch;
            }
            _steerId = None;
        }
        if (_actionId != None && !_present.Contains(_actionId))
        {
            if (!_actionMoved && time - _actionDownTime < ActionTapMaxDuration)
                jump = true;
            _actionId = None;
        }
        _known.IntersectWith(_present);

        Steering = false;
        Brake = false;
        foreach (var f in fingers)
        {
            // Роль даётся только в момент касания: оставшийся на экране второй палец
            // не становится рулём.
            if (_known.Add(f.Id))
            {
                if (_steerId == None)
                {
                    _steerId = f.Id;
                    _steerDownTime = time;
                    _steerDownPos = f.Position;
                    _steerMoved = false;
                    _targetBeforeTouch = Target;
                }
                else if (_actionId == None)
                {
                    _actionId = f.Id;
                    _actionDownTime = time;
                    _actionDownPos = f.Position;
                    _actionMoved = false;
                }
            }

            if (f.Id == _steerId)
            {
                if ((f.Position - _steerDownPos).sqrMagnitude > slopSq)
                    _steerMoved = true;
                if (_steerMoved || time - _steerDownTime >= SteerHoldDelay)
                {
                    Steering = true;
                    float x = (f.Position.x / Mathf.Max(screenWidth, 1f) - 0.5f) * 2f / spanFraction;
                    Target = Mathf.Clamp(x, -1f, 1f);
                }
            }
            else if (f.Id == _actionId)
            {
                if ((f.Position - _actionDownPos).sqrMagnitude > slopSq)
                    _actionMoved = true;
                Brake = _actionMoved || time - _actionDownTime >= ActionTapMaxDuration;
            }
        }
        return jump;
    }

    // Респавн: цель в центр. Касания не забываются — удерживаемый палец рулит дальше.
    public void ResetTarget()
    {
        Target = 0f;
        _targetBeforeTouch = 0f;
    }
}
