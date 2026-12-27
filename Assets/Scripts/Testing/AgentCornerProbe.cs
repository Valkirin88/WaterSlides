using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

// -----------------------------------------------------------------------------
// ДИАГНОСТИЧЕСКИЙ ЗОНД (временный, создаётся AgentTestBridge только на время
// автоматического тест-заезда). Симулирует ввод (газ W + руление к стенке),
// каждый физический шаг пишет CSV со состоянием тела и внутренними таймерами
// PlayerView (через reflection, ничего не меняя), а резкие рывки скорости и
// телепорты позиции фиксирует отдельными событиями. Удалить после отладки.
// -----------------------------------------------------------------------------
[DefaultExecutionOrder(200)]
public class AgentCornerProbe : MonoBehaviour
{
    public static bool Running { get; private set; }
    public static bool Finished { get; private set; }
    public static string LastCsvPath { get; private set; }

    public string SteerMode = "alt"; // right | left | alt | none | hold | lean (см. Update)
    public float Duration = 60f;
    public string OutputDir;

    PlayerView _view;
    Rigidbody _rb;
    object _inputController;
    PropertyInfo _inputCurrentProp;
    Type _inputStateType;

    // PlayerView internals (только чтение). Путевая модель: большая часть
    // телеметрии — публичные свойства (RideSpeed/RideLateral/...), reflection
    // остался для пары приватных таймеров.
    FieldInfo _fTimeSince, _fContain, _fSuppress, _fSteerInput, _fCurvature;

    StreamWriter _csv;
    StreamWriter _events;
    float _t;
    float _airTime, _airJumpCheckAt = -1f, _airJumpHipsY;
    bool _airJumpDone, _jumpPending, _jumpSent;
    Transform _hips;
    float HipsY()
    {
        if (_hips == null && _view != null)
        {
            var anim = _view.GetComponentInChildren<Animator>();
            if (anim != null && anim.isHuman)
                _hips = anim.GetBoneTransform(HumanBodyBones.Hips);
        }
        return _hips != null ? _hips.position.y : 0f;
    }
    Vector3 _prevVel;
    Vector3 _prevPos;
    bool _prevValid;
    bool _prevRiding;
    int _eventCount;
    float _nextAudioLog;
    float _nextHopAt = 3f, _airJumpAt = -1f;
    int _hopCount;

    // "drops" — стенд посадки: тело раз за разом бросают на жёлоб текущей горки в
    // состояниях «сразу после прыжка» (jump), «после вылета за борт» (flyout) и
    // «обычное падение» (free). Итог по каждому — сел / пролетел / не долетел.
    static readonly string[] DropCases = { "free", "jump", "flyout" };
    readonly int[,] _dropStats = new int[3, 3];
    WaterSlides.WaterSlideGenerator _dropSlide;
    int _dropIndex = -1;
    float _dropUntil;
    bool _dropLanded, _dropPierced;

    void TickDrops()
    {
        const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
        if (_dropSlide == null)
        {
            if (!_view.IsOnSlide)
                return;
            _dropSlide = _view.CurrentSlide;
            Time.timeScale = 3f;
        }
        if (_dropIndex >= 0)
        {
            _dropLanded |= _view.IsOnSlide && !_dropPierced;
            if (_t < _dropUntil && !_dropLanded && !_dropPierced)
                return;
            _dropStats[_dropIndex % 3, _dropLanded ? 0 : _dropPierced ? 1 : 2]++;
        }

        _dropIndex++;
        _dropLanded = _dropPierced = false;
        _dropUntil = _t + 0.55f;
        int kind = _dropIndex % 3, n = _dropIndex / 3;
        var frames = _dropSlide.RideFrames;
        var frame = frames[(int)((0.05f + 0.85f * (n * 0.618f % 1f)) * (frames.Count - 1))];
        float along = 14f + n % 3 * 6f, into = 6f + n % 4 * 6f;
        Vector3 up = frame.Up.normalized, fwd = frame.Forward.normalized;
        Vector3 velocity = fwd * along - up * into;
        var type = typeof(PlayerView);
        _rb.rotation = Quaternion.LookRotation(fwd, up);
        Vector3 floor = frame.Position - up * _dropSlide.FlumeDepth;
        Vector3 start = floor + up * (0.5f + into * 0.12f) - fwd * (along * 0.12f);
        _rb.position = start - _rb.rotation * _rb.centerOfMass;
        type.GetField("_guideSuppressTimer", F).SetValue(_view, 0f);
        type.GetMethod("RestoreIgnoredSlideCollision", F).Invoke(_view, null);
        type.GetField("_currentSlide", F).SetValue(_view, _dropSlide);
        type.GetField("_crestHopTimer", F).SetValue(_view, 0f);
        type.GetField("_timeSinceSlideContact", F).SetValue(_view, 0.4f);
        type.GetField("_hasLastSweepCenter", F).SetValue(_view, false);
        if (kind == 2)
            type.GetMethod("IgnoreSlideCollision", F).Invoke(_view, new object[] { _dropSlide, 0.8f });
        type.GetMethod("DetachFromSlide", F).Invoke(_view, new object[] { velocity, kind == 0 ? 0f : kind == 1 ? 0.4f : 0.8f });
        _prevValid = false;
    }
    Vector3 _prevCenter;
    readonly RaycastHit[] _pierceHits = new RaycastHit[16];
    WaterSlides.WaterSlideGenerator _jumpedFrom;
    readonly StringBuilder _sb = new();

    Camera _camera;
    Vector3 _lastRimPoint;
    Vector3 _lastRimUp;
    float _lastRimTime = float.NegativeInfinity;
    float _lastCamEventTime = float.NegativeInfinity;

    void Awake()
    {
        Running = true;
        Finished = false;
        // Игра не должна вставать на паузу, когда окно редактора теряет фокус —
        // тест гоняется под внешним управлением.
        Application.runInBackground = true;
    }

    void Start()
    {
        try
        {
            BackupProgress();
            _view = FindFirstObjectByType<PlayerView>();
            var entry = FindFirstObjectByType<EntryPoint>();
            if (_view == null || entry == null)
            {
                Fail("PlayerView/EntryPoint не найдены в сцене");
                return;
            }

            _rb = _view.Rigidbody;

            var epType = typeof(EntryPoint);
            _inputController = epType.GetField("_inputController", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(entry);
            if (_inputController == null)
            {
                Fail("_inputController недоступен");
                return;
            }
            _inputCurrentProp = _inputController.GetType().GetProperty("Current");
            _inputStateType = typeof(InputController.State);

            var vt = typeof(PlayerView);
            const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
            _fTimeSince = vt.GetField("_timeSinceSlideContact", F);
            _fContain = vt.GetField("_landingContainTimer", F);
            _fSuppress = vt.GetField("_guideSuppressTimer", F);
            _fSteerInput = vt.GetField("_slideSteerInput", F);
            _fCurvature = vt.GetField("_smoothedCurvature", F);

            Directory.CreateDirectory(OutputDir);
            string stamp = DateTime.Now.ToString("HHmmss");
            LastCsvPath = Path.Combine(OutputDir, $"run_{stamp}.csv");
            _csv = new StreamWriter(LastCsvPath, false, Encoding.UTF8);
            _events = new StreamWriter(Path.Combine(OutputDir, $"run_{stamp}_events.txt"), false, Encoding.UTF8);
            if (SteerMode == "rebuild" || SteerMode == "gaps" || SteerMode == "gaps2" || SteerMode == "airsteer")
                StartCoroutine(MoveStart());
            _csv.WriteLine("t;px;py;pz;speed;vx;vy;vz;dv;posSnap;riding;rideSpeed;lateral;latVel;pathS;curv;steer;tSince;contain;suppress;danger");
            _events.WriteLine($"# Тест-заезд (путевая модель): steer={SteerMode}, duration={Duration}");
        }
        catch (Exception e)
        {
            Fail(e.ToString());
        }
    }

    // Прогресс трассы (стартовая горка, лучшая) общий с игрой пользователя: после
    // заезда возвращается таким, каким был до него.
    static readonly string[] ProgressInts = { "Seed", "Index", "Best" };
    static readonly string[] ProgressFloats = { "CX", "CY", "CZ", "EX", "EY", "EZ", "Catch" };
    readonly Dictionary<string, float> _savedFloats = new();
    readonly Dictionary<string, int> _savedInts = new();
    string _progressKey;
    bool _progressSaved;

    void BackupProgress()
    {
        _progressKey = "WaterSlides.Course." + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + ".";
        foreach (var n in ProgressInts)
            if (PlayerPrefs.HasKey(_progressKey + n)) _savedInts[n] = PlayerPrefs.GetInt(_progressKey + n);
        foreach (var n in ProgressFloats)
            if (PlayerPrefs.HasKey(_progressKey + n)) _savedFloats[n] = PlayerPrefs.GetFloat(_progressKey + n);
        _progressSaved = true;
    }

    void RestoreProgress()
    {
        if (!_progressSaved)
            return;
        foreach (var n in ProgressInts)
            if (_savedInts.TryGetValue(n, out int v)) PlayerPrefs.SetInt(_progressKey + n, v); else PlayerPrefs.DeleteKey(_progressKey + n);
        foreach (var n in ProgressFloats)
            if (_savedFloats.TryGetValue(n, out float v)) PlayerPrefs.SetFloat(_progressKey + n, v); else PlayerPrefs.DeleteKey(_progressKey + n);
        PlayerPrefs.Save();
    }

    // "rebuild" — после правки генератора: трасса того же зерна строится заново с первой
    // горки, старт остаётся на горке с тем же номером, но в новом месте. Заодно пишет
    // отчёт о прыжках (jump_report.txt) по всем построенным горкам.

    System.Collections.IEnumerator MoveStart()
    {
        const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
        var course = FindFirstObjectByType<WaterSlides.WaterSlideCourse>();
        while (course.IsGenerating)
            yield return null;
        int savedIndex = _savedInts["Index"];
        var origin = course.transform.position + Vector3.up * 25f;
        PlayerPrefs.SetInt(_progressKey + "Index", 0);
        foreach (var n in ProgressFloats)
            PlayerPrefs.SetFloat(_progressKey + n, n == "CX" ? origin.x : n == "CY" ? origin.y : n == "CZ" ? origin.z : 0f);
        course.SlideCount = Mathf.Max(savedIndex + 1, 16);
        var type = typeof(WaterSlides.WaterSlideCourse);
        yield return course.StartCoroutine((System.Collections.IEnumerator)type.GetMethod("BuildFreshCourseRoutine", F).Invoke(course, null));

        var states = (System.Collections.IDictionary)type.GetField("_startStates", F).GetValue(course);
        Vector3 Pos(object s) => (Vector3)s.GetType().GetField("CursorPos").GetValue(s);
        var saved = new Vector3(_savedFloats["CX"], _savedFloats["CY"], _savedFloats["CZ"]);
        float miss = Vector3.Distance(Pos(states[savedIndex]), saved);
        string report = $"зерно {_savedInts["Seed"]}: горка {savedIndex + 1} сдвинулась на {miss:F4} м";
        {
            object state = states[savedIndex];
            var dir = (Vector3)state.GetType().GetField("EntryDir").GetValue(state);
            var pos = Pos(state);
            _savedFloats["CX"] = pos.x; _savedFloats["CY"] = pos.y; _savedFloats["CZ"] = pos.z;
            _savedFloats["EX"] = dir.x; _savedFloats["EY"] = dir.y; _savedFloats["EZ"] = dir.z;
            _savedFloats["Catch"] = (float)state.GetType().GetField("CatchLength").GetValue(state);
            report += $"; старт в {pos}";
        }
        File.WriteAllText(Path.Combine(OutputDir, "rebuild_result.txt"), report);
        Type.GetType("WaterSlideJumpAnalysis, Assembly-CSharp-Editor")?.GetMethod("Analyze")?.Invoke(null, null);
        if (SteerMode == "gaps" || SteerMode == "gaps2")
            yield return JumpEveryGap(course, SteerMode == "gaps2");
        if (SteerMode == "airsteer")
            yield return SteerEveryExit(course);
        FinishRun("трасса перестроена");
    }

    // "airsteer" — руль сразу после отрыва в конце каждой горки: в езде палец в центре,
    // в воздухе у правого края. Пишет боковую скорость через 0.15 и 0.4 с (строки AIRSTEER).
    bool _steerReleased;
    System.Collections.IEnumerator SteerEveryExit(WaterSlides.WaterSlideCourse course)
    {
        const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
        course.SlideCount = 5;
        Time.timeScale = 2f;
        var slides = new List<WaterSlides.WaterSlideGenerator>(course.Slides);
        for (int n = 0; n < (slides.Count - 1) * 3 && !Finished; n++)
        {
            var from = slides[n / 3];
            if (from == null)
                continue;
            var frames = from.RideFrames;
            int i = frames.Count - 1;
            for (float left = 12f; i > 0 && left > 0f; i--)
                left -= Vector3.Distance(frames[i].Position, frames[i - 1].Position);
            float speed = 16f + n % 3 * 7f;
            yield return new WaitForFixedUpdate();
            _rb.rotation = Quaternion.LookRotation(frames[i].Forward, frames[i].Up);
            _rb.position = frames[i].Position + frames[i].Up * (0.4f - from.FlumeDepth) - _rb.rotation * _rb.centerOfMass;
            _rb.linearVelocity = frames[i].Forward * speed;
            typeof(PlayerView).GetField("_hasLastSweepCenter", F).SetValue(_view, false);
            typeof(PlayerView).GetMethod("AttachToSlide", F).Invoke(_view, new object[] { from });
            float until = _t + 2f, air = 0f, early = 0f, held = 0f;
            _steerReleased = false;
            bool hop = false, done = false;
            float left0 = 0f;
            while (!done && _t < until && !Finished)
            {
                yield return new WaitForFixedUpdate();
                if (_view.IsOnSlide)
                {
                    air = 0f;
                    continue;
                }
                if (air == 0f)
                {
                    hop = _view.IsCrestHop;
                    left0 = Vector3.Dot(frames[^1].Position - _rb.worldCenterOfMass, frames[^1].Forward);
                }
                air += Time.fixedDeltaTime;
                float side = Vector3.Dot(_rb.linearVelocity, Vector3.Cross(Vector3.up, _view.FlightHeading).normalized);
                if (early == 0f && air >= 0.15f)
                    early = side;
                if (held == 0f && air >= 0.4f)
                {
                    held = side;
                    _steerReleased = true; // отпустили: боковая скорость должна остаться
                }
                done = air >= 0.7f;
                if (done)
                    _events.WriteLine($"AIRSTEER {n / 3 + 1} v={speed:F0}: до края {left0:F1} м, подскок={(hop ? 1 : 0)}, вбок {early:F1} → {held:F1}, отпущен → {side:F1} м/с");
            }
        }
        Time.timeScale = 1f;
    }

    // "gaps" — перелёт с каждой горки на следующую: тело ставится за 10 м до края,
    // дальше едет и прыгает как "jumper". Итог — строки GAP. "gaps2" — как игрок по
    // прицелу: на спаде дуги, если прогноз мимо следующей горки, второй прыжок.
    System.Collections.IEnumerator JumpEveryGap(WaterSlides.WaterSlideCourse course, bool secondJump)
    {
        const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
        course.SlideCount = 5;
        SteerMode = "jumper";
        Time.timeScale = 2f;
        var slides = new List<WaterSlides.WaterSlideGenerator>(course.Slides);
        // Каждый перелёт — на двух скоростях; первая проба разогревочная.
        for (int n = -1; n < (slides.Count - 1) * 2 && !Finished; n++)
        {
            int k = Mathf.Max(n, 0) / 2;
            var from = slides[k];
            var to = slides[k + 1];
            if (from == null || to == null)
            {
                _events.WriteLine($"GAP {k + 1}->{k + 2}: горка уже удалена");
                continue;
            }
            var frames = from.RideFrames;
            int i = frames.Count - 1;
            for (float left = 10f; i > 0 && left > 0f; i--)
                left -= Vector3.Distance(frames[i].Position, frames[i - 1].Position);
            float speed = n % 2 == 0 ? 16f : 22f;
            yield return new WaitForFixedUpdate();
            _rb.rotation = Quaternion.LookRotation(frames[i].Forward, frames[i].Up);
            _rb.position = frames[i].Position + frames[i].Up * (0.4f - from.FlumeDepth) - _rb.rotation * _rb.centerOfMass;
            _rb.linearVelocity = frames[i].Forward * speed;
            typeof(PlayerView).GetField("_hasLastSweepCenter", F).SetValue(_view, false);
            typeof(PlayerView).GetMethod("AttachToSlide", F).Invoke(_view, new object[] { from });
            _jumpedFrom = null;
            _jumpPending = false;
            float until = _t + 4f;
            bool landed = false;
            string pass = "";
            bool saved = false;
            var entry = to.RideFrames[0];
            while (!landed && _t < until && !Finished)
            {
                yield return new WaitForFixedUpdate();
                landed = _view.IsOnSlide && _view.CurrentSlide == to;
                if (secondJump && !saved && !_view.IsOnSlide && _jumpedFrom == from && _rb.linearVelocity.y < -2f
                    && !(_view.TryPredictLanding(3f, out _, out _, out var aim) && aim == to))
                {
                    saved = true;
                    _jumpPending = true;
                }
                Vector3 rel = _rb.worldCenterOfMass - entry.Position;
                if (pass == "" && Vector3.Dot(rel, Vector3.ProjectOnPlane(entry.Forward, Vector3.up)) > 0f)
                    pass = $"над дном края {Vector3.Dot(rel, entry.Up) + to.FlumeDepth:F1}, вбок {Vector3.Dot(rel, Vector3.Cross(entry.Up, entry.Forward).normalized):F1} из {to.RideHalfWidth:F1}";
            }
            _events.WriteLine($"GAP {k + 1}->{k + 2} v={speed:F0} перепад={frames[^1].Position.y - to.RideFrames[0].Position.y:F1}: {(landed ? $"сел, s={_view.RidePathDistance:F0}" : "НЕ ДОЛЕТЕЛ")}{(saved ? " (второй прыжок)" : "")} | {pass}");
        }
        Time.timeScale = 1f;
    }

    void Fail(string message)
    {
        try
        {
            File.WriteAllText(Path.Combine(OutputDir ?? ".", "probe_error.txt"), message);
        }
        catch { }
        Running = false;
        Finished = true;
        enabled = false;
    }

    // Руление по расписанию: разгон без руля, затем полосы вправо/влево с паузами.
    // В воздухе руль отпускается (как живой игрок): иначе стрейф уводит дугу
    // прыжка мимо приземления и заезд вырождается в падения в пустоту.
    float CurrentTurnAxis()
    {
        // "airhold" — руль зажат ВСЕГДА, включая воздух и стартовое падение:
        // проверка блокировки руления до первого касания горки.
        if (SteerMode == "airhold")
            return 1f;

        // "aim" — на горке руль свободен, в воздухе стрейф доворачивает к ближайшей
        // точке СЛЕДУЮЩЕЙ горки (имитация игрока, который целится в приземление):
        // проверка бесконечной трассы, где без доворота прыжок законно промахивается.
        if (SteerMode == "aim" || SteerMode == "drive" || SteerMode == "hold" || SteerMode == "lean" || SteerMode == "hopjump")
            return _view != null && !_view.IsOnSlide ? AimAtNextSlide() : 0f;

        if ((SteerMode == "jumper" || SteerMode == "nojump") && _view != null)
            return _view.IsOnSlide ? 0f : AimAtLanding();

        if (_view != null && !_view.IsOnSlide)
            return 0f;

        switch (SteerMode)
        {
            case "right": return _t < 4f ? 0f : 1f;
            case "left": return _t < 4f ? 0f : -1f;
            case "none": return 0f;
            case "gas": return 0f;
            default: // alt
                if (_t < 4f) return 0f;
                float cycle = (_t - 4f) % 30f;
                if (cycle < 12f) return 1f;
                if (cycle < 15f) return 0f;
                if (cycle < 27f) return -1f;
                return 0f;
        }
    }

    // Как игрок по прицелу: доворот к точке следующей горки, где дуга опустится до
    // её уровня. Плавный, без раскачки (AimAtNextSlide бьёт стрейфом из упора в упор).
    float AimAtLanding()
    {
        var next = _view.NextSlide;
        if (next == null || next.RideFrames == null)
            return 0f;
        Vector3 heading = _view.FlightHeading;
        Vector3 right = Vector3.Cross(Vector3.up, heading).normalized;
        Vector3 pos = _view.BodyCenter;
        Vector3 vel = _rb.linearVelocity;
        float forward = Mathf.Max(Vector3.Dot(vel, heading), 1f);
        float g = Physics.gravity.magnitude * _view.GravityMultiplier;
        foreach (var f in next.RideFrames)
        {
            float t = Vector3.Dot(f.Position - pos, heading) / forward;
            if (t < 0f || pos.y + vel.y * t - 0.5f * g * t * t > f.Position.y + 0.4f)
                continue;
            float error = Vector3.Dot(f.Position - pos, right) - Vector3.Dot(vel, right) * 0.15f;
            return Mathf.Clamp(error * 0.8f, -1f, 1f);
        }
        return 0f;
    }

    float AimAtNextSlide()
    {
        var course = FindFirstObjectByType<WaterSlides.WaterSlideCourse>();
        if (course == null || _view.CurrentSlide == null)
            return 0f;

        var slides = course.Slides;
        int idx = -1;
        for (int i = 0; i < slides.Count; i++)
            if (slides[i] == _view.CurrentSlide) { idx = i; break; }
        if (idx < 0)
            return 0f;

        // Цель — ближайшая к точке «8 м впереди по курсу» точка ТЕКУЩЕЙ или следующей
        // горки: отрыв на перегибе посреди горки должен возвращать на неё же, а не
        // уводить стрейфом к следующей (так заезд 2026-10-26 падал в пустоту).
        Vector3 heading = _view.FlightHeading;
        Vector3 pos = _view.MovementTransform.position;
        Vector3 probe = pos + heading * 8f;
        Vector3 best = Vector3.zero;
        float bestSq = float.MaxValue;
        for (int s = idx; s <= idx + 1 && s < slides.Count; s++)
        {
            foreach (var f in slides[s].RideFrames)
            {
                Vector3 d = f.Position - probe;
                d.y = 0f;
                if (d.sqrMagnitude < bestSq) { bestSq = d.sqrMagnitude; best = f.Position; }
            }
        }

        Vector3 right = Vector3.Cross(Vector3.up, heading).normalized;
        float error = Vector3.Dot(best - pos, right);
        return Mathf.Abs(error) < 0.3f ? 0f : Mathf.Sign(error);
    }

    // "drive" — «внимательный игрок»: на горке тормозит S, если в ближайших ~1.2 с
    // пути есть поворот, который на текущей скорости не удержать (v²·κ > 0.8·сцепление);
    // иначе газ до 15 м/с. Проверка правила «тормозишь — держишься, нет — вылетаешь».
    bool NeedsBrakeAhead(float speed)
    {
        var slide = _view.CurrentSlide;
        if (slide == null || !_view.IsOnSlide)
            return false;

        var frames = slide.RideFrames;
        if (frames == null || frames.Count < 3)
            return false;

        Vector3 pos = _view.MovementTransform.position;
        int start = 0;
        float bestSq = float.MaxValue;
        for (int i = 0; i < frames.Count; i++)
        {
            float d = (frames[i].Position - pos).sqrMagnitude;
            if (d < bestSq) { bestSq = d; start = i; }
        }

        // Перед концом горки — сброс до расчётной скорости прыжка (как внимательный
        // игрок): на потолке скорости вход следующей горки перелетается.
        var course = FindFirstObjectByType<WaterSlides.WaterSlideCourse>();
        if (course != null)
        {
            float exitTarget = course.AssumedExitSpeed * 1.05f;
            if (speed > exitTarget)
            {
                float remaining = 0f;
                for (int i = frames.Count - 1; i > start; i--)
                    remaining += Vector3.Distance(frames[i - 1].Position, frames[i].Position);
                float brakeDist = (speed * speed - exitTarget * exitTarget) / (2f * Mathf.Max(_view.BrakeDeceleration, 1f)) + 3f;
                if (remaining < brakeDist)
                    return true;
            }
        }

        float lookahead = Mathf.Clamp(speed * 1.2f + 4f, 8f, 40f);
        float travelled = 0f, chunk = 0f;
        Vector3 chunkFwd = frames[start].Forward;
        float grip = _view.CorneringGrip * 0.8f;
        for (int j = start + 1; j < frames.Count && travelled < lookahead; j++)
        {
            float step = Vector3.Distance(frames[j - 1].Position, frames[j].Position);
            travelled += step;
            chunk += step;
            if (chunk < 1.2f)
                continue;
            Vector3 up = frames[j].Up;
            Vector3 a = Vector3.ProjectOnPlane(chunkFwd, up);
            Vector3 b = Vector3.ProjectOnPlane(frames[j].Forward, up);
            if (a.sqrMagnitude > 0.04f && b.sqrMagnitude > 0.04f)
            {
                float kappa = Vector3.Angle(a, b) * Mathf.Deg2Rad / chunk;
                if (kappa > 1e-3f && speed * speed * kappa > grip)
                    return true;
            }
            chunk = 0f;
            chunkFwd = frames[j].Forward;
        }

        return false;
    }

    void Update()
    {
        if (Finished || _view == null || _inputCurrentProp == null)
            return;

        // Перезаписываем состояние ввода ПОСЛЕ EntryPoint.Update (порядок 200 > 100):
        // газ до потолка скорости, руль по расписанию. Режим "brake" — вместо руля
        // на t=8..16 зажат тормоз S (проверка провала ниже минимальной скорости).
        float speed = _rb != null ? _rb.linearVelocity.magnitude : 0f;
        bool braking = (SteerMode == "brake" && _t >= 8f && _t < 16f)
            || (SteerMode == "drive" && NeedsBrakeAhead(speed))
            // Внимательный игрок тормозит, когда шкала скорости краснеет.
            || ((SteerMode == "jumper" || SteerMode == "nojump" || SteerMode == "hopjump") && (_view.CornerDanger > 0.9f || (_view.IsOnSlide && speed > 26f)));
        // "gas" — W зажат ПОСТОЯННО (без потолка 15): проверка выноса по инерции
        // на полном газу, когда регулятор поворотов отключён зажатым газом.
        bool fullGas = SteerMode == "gas";
        // "slider" — руль-ползунок (палец): цель поперечного положения качается
        // синусом ±1 с периодом ~8 с, в воздухе стрейф по той же цели.
        bool slider = SteerMode == "slider";
        float sliderTarget = slider ? Mathf.Sin(_t * 0.8f) : 0f;
        // "hold" — палец неподвижно в центре (игрок не рулит): проверка, что без руля
        // в поворотах выносит. "lean" — палец «ложится» внутрь текущего поворота
        // (по сглаженной кривизне пути): проверка, что с рулём держится. В обоих
        // режимах газа нет (у живого игрока его тоже нет), в воздухе — доворот к
        // следующей горке, как в "aim".
        bool hold = SteerMode == "hold" || SteerMode == "drops" || SteerMode == "airsteer";
        bool lean = SteerMode == "lean" || SteerMode == "flysteer" || SteerMode == "airjump" || SteerMode == "jumper" || SteerMode == "nojump" || SteerMode == "hopjump";
        // "airjump" — как lean, плюс один прыжок в воздухе через 0.5 с полёта;
        // в события пишется vy до прыжка и через 0.3 с (капсула и таз куклы).
        // Прыжок держится, пока шаг физики его не заберёт (как защёлка InputController):
        // нажатие на один кадр Update терялось, если в этот кадр не было FixedUpdate.
        if (_jumpSent)
            _jumpPending = _jumpSent = false;
        bool jumpNow = false;
        if (SteerMode == "airjump")
        {
            if (_view.IsOnSlide)
            {
                _airTime = 0f;
                _airJumpDone = false;
            }
            else
            {
                _airTime += Time.deltaTime;
                if (!_airJumpDone && _airTime > 0.5f)
                {
                    _jumpPending = true;
                    _airJumpDone = true;
                    _airJumpCheckAt = _t + 0.3f;
                    _airJumpHipsY = HipsY();
                    _events?.WriteLine($"t={_t:F3} AIRJUMP vy_before={(_rb != null ? _rb.linearVelocity.y : 0f):F2} hipsY={_airJumpHipsY:F2}");
                }
            }
            if (_airJumpCheckAt > 0f && _t >= _airJumpCheckAt)
            {
                _events?.WriteLine($"t={_t:F3} AIRJUMP_AFTER vy={(_rb != null ? _rb.linearVelocity.y : 0f):F2} hipsDy={HipsY() - _airJumpHipsY:F2}");
                _airJumpCheckAt = -1f;
            }
        }
        // "jumper" — как lean, плюс прыжок с последних 3 м каждой горки: проверка, что
        // с прыжком перелёт на следующую горку получается (а в "lean" — нет).
        if (!_view.HasSlideContactSinceSpawn)
            _jumpedFrom = null;
        if (SteerMode == "jumper" && _view.IsOnSlide && !_jumpPending && _view.CurrentSlide != null)
        {
            var frames = _view.CurrentSlide.RideFrames;
            float total = 0f;
            for (int i = 1; i < frames.Count; i++)
                total += Vector3.Distance(frames[i - 1].Position, frames[i].Position);
            // Одно нажатие на горку: второе сразу ушло бы в воздушный прыжок.
            if (total - _view.RidePathDistance < 5f && _jumpedFrom != _view.CurrentSlide)
            {
                _jumpedFrom = _view.CurrentSlide;
                _jumpPending = true;
                _events?.WriteLine($"t={_t:F3} JUMP v={_view.RideSpeed:F1} left={total - _view.RidePathDistance:F1}");
            }
        }
        // "hopjump" — прыжки посреди горки с посадкой на неё же; каждый второй — со
        // вторым прыжком в воздухе у самой поверхности. Ловит пролёты (PIERCE).
        if (SteerMode == "hopjump" && !_jumpPending)
        {
            if (_view.IsOnSlide)
            {
                if (_airJumpAt > 0f)
                    _airJumpAt = -1f;
                if (_t >= _nextHopAt)
                {
                    _jumpPending = true;
                    _hopCount++;
                    _nextHopAt = _t + 1.6f;
                    _airJumpAt = _hopCount % 2 == 0 ? _t + 0.45f + 0.1f * (_hopCount / 2 % 4) : -1f;
                    _events?.WriteLine($"t={_t:F3} HOP #{_hopCount} v={_view.RideSpeed:F1} s={_view.RidePathDistance:F0}");
                }
            }
            else if (_airJumpAt > 0f && _t >= _airJumpAt)
            {
                _airJumpAt = -1f;
                _jumpPending = true;
                _events?.WriteLine($"t={_t:F3} HOP_AIRJUMP vy={_rb.linearVelocity.y:F1}");
            }
        }
        float leanTarget = 0f;
        if (lean && _view.IsOnSlide && _fCurvature != null)
        {
            float k = (float)_fCurvature.GetValue(_view);
            leanTarget = Mathf.Abs(k) > 0.01f ? Mathf.Sign(k) : 0f;
        }
        // "flysteer" — как lean, но в воздухе палец у правого края: руль после вылета за борт.
        bool airSteer = !_steerReleased && (SteerMode == "airsteer" || SteerMode == "flysteer") && !_view.IsOnSlide && _view.HasSlideContactSinceSpawn;
        bool finger = slider || hold || lean;
        float fingerTarget = airSteer ? 1f : slider ? sliderTarget : leanTarget;
        var state = new InputController.State
        {
            TurnAxis = airSteer ? 1f : SteerMode == "brake" ? 0f : (slider ? sliderTarget : CurrentTurnAxis()),
            ThrottleAxis = braking ? -1f : (hold || lean ? 0f : (fullGas || speed < 15f ? 1f : 0f)),
            JumpPressed = _jumpPending || ((InputController.State)_inputCurrentProp.GetValue(_inputController)).JumpPressed,
            LateralTarget = fingerTarget,
            HasLateralTarget = finger
        };
        _inputCurrentProp.SetValue(_inputController, state);
        // Через защёлку самого InputController: без неё нажатие терялось, когда в кадр
        // не попадал шаг физики, — выглядело как недолёт.
        if (_jumpPending)
            typeof(InputController).GetField("_jumpLatched", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(_inputController, true);
        _jumpSent = _jumpPending;
    }

    // Покадровая запись камеры и тела (run_*_frames.csv) — для замера плавности.
    StreamWriter _frames;
    static readonly string[] CamFieldNames = { "_followPoint", "_centerBias", "_extraPitch", "_occlusionDistance", "_rimLift", "_shakeStrength" };
    readonly FieldInfo[] _camFields = new FieldInfo[CamFieldNames.Length];
    PlayerCamera _playerCamera;

    void LogFrame()
    {
        if (_playerCamera == null && (_playerCamera = _camera.GetComponent<PlayerCamera>()) == null)
            return;
        var ci = CultureInfo.InvariantCulture;
        if (_frames == null)
        {
            _frames = new StreamWriter(LastCsvPath.Replace(".csv", "_frames.csv"), false, Encoding.UTF8);
            _frames.WriteLine("t;dt;riding;hop;cx;cy;cz;cpitch;cyaw;croll;bx;by;bz;qx;qy;qz;qw;speed;fx;fy;fz;biasx;biasy;biasz;extra;occ;rim;shake;fov;s;lat");
            for (int i = 0; i < CamFieldNames.Length; i++)
                _camFields[i] = typeof(PlayerCamera).GetField(CamFieldNames[i], BindingFlags.NonPublic | BindingFlags.Instance);
        }
        var c = _camera.transform;
        Vector3 e = c.eulerAngles, b = _view.BodyCenter;
        Quaternion q = _view.MovementTransform.rotation;
        _sb.Clear();
        void N(float v) => _sb.Append(v.ToString("F6", ci)).Append(';');
        void V(Vector3 v) { N(v.x); N(v.y); N(v.z); }
        N(Time.time); N(Time.deltaTime); N(_view.IsOnSlide ? 1 : 0); N(_view.IsAirborneHopNearSlide ? 1 : 0);
        V(c.position); V(e); V(b); N(q.x); N(q.y); N(q.z); N(q.w); N(_rb.linearVelocity.magnitude);
        for (int i = 0; i < _camFields.Length; i++)
        {
            object v = _camFields[i]?.GetValue(_playerCamera);
            if (v is Vector3 vec) V(vec); else N(v is float x ? x : 0f);
        }
        N(_camera.fieldOfView); N(_view.RidePathDistance); N(_view.RideLateral);
        _frames.WriteLine(_sb.ToString());
    }

    // Камера двигается в LateUpdate — здесь же меряем её высоту над плоскостью
    // кромки жёлоба. «Камера завалилась за горку» = клиренс ушёл в минус.
    void LateUpdate()
    {
        if (Finished || _view == null || _events == null)
            return;

        if (_camera == null)
        {
            _camera = _view.GetComponentInChildren<Camera>(true);
            if (_camera == null)
                return;
        }

        LogFrame();

        bool hasRim = _view.TryGetFlumeRimPlane(out Vector3 rimPoint, out Vector3 rimUp);
        if (hasRim)
        {
            _lastRimPoint = rimPoint;
            _lastRimUp = rimUp;
            _lastRimTime = _t;
        }

        bool staleValid = !hasRim && _t - _lastRimTime < 2f;
        if (!hasRim && !staleValid)
            return;

        Vector3 p = hasRim ? rimPoint : _lastRimPoint;
        Vector3 up = hasRim ? rimUp : _lastRimUp;
        float clearance = Vector3.Dot(_camera.transform.position - p, up);

        // Не чаще 4 раз в секунду, только реальные нырки ниже кромки.
        if (clearance < 0.1f && _t - _lastCamEventTime > 0.25f)
        {
            _lastCamEventTime = _t;
            _events.WriteLine(
                $"t={_t:F3} CAM_BELOW_RIM clearance={clearance:F2} rim={(hasRim ? "live" : "stale")} " +
                $"onSlide={(_view.IsOnSlide ? 1 : 0)} camY={_camera.transform.position.y:F2}");
            _eventCount++;
        }

        // Подтягивание камеры к игроку во время езды (полная дистанция ~5.6 м):
        // ближе 4 м при контакте — сработал какой-то из клампов заслонения.
        float camDist = Vector3.Distance(_camera.transform.position, _view.MovementTransform.position + Vector3.up);
        if (camDist < 4f && _view.IsOnSlide && _t - _lastCamEventTime > 0.25f)
        {
            _lastCamEventTime = _t;
            _events.WriteLine($"t={_t:F3} CAM_PULLED_IN dist={camDist:F2} clearance={clearance:F2}");
            _eventCount++;
        }

        // Отставание камеры в полёте: игрок улетел заметно дальше штатной дистанции —
        // камеру где-то держит кламп, а потом она догонит рывком.
        if (camDist > 9f && !_view.IsOnSlide && _t - _lastCamEventTime > 0.25f)
        {
            _lastCamEventTime = _t;
            _events.WriteLine($"t={_t:F3} CAM_LAG dist={camDist:F2}");
            _eventCount++;
        }
    }

    void FixedUpdate()
    {
        if (Finished || _view == null || _rb == null || _csv == null)
            return;

        _t += Time.fixedDeltaTime;
        if (_t >= Duration)
        {
            FinishRun("время вышло");
            return;
        }

        try
        {
            Vector3 pos = _rb.position;
            Vector3 vel = _rb.linearVelocity;
            bool riding = _view.IsOnSlide;

            float dv = 0f, posSnap = 0f;
            if (_prevValid)
            {
                // Ожидаемое изменение скорости за шаг — гравитация; всё сверх — «пинок».
                Vector3 gStep = (riding ? Physics.gravity * _view.GravityMultiplier : _view.FlightAcceleration(_prevVel)) * Time.fixedDeltaTime;
                dv = (vel - _prevVel - gStep).magnitude;
                // Ожидаемое смещение — интеграция скорости; всё сверх — телепорт позиции.
                posSnap = (pos - _prevPos - _prevVel * Time.fixedDeltaTime).magnitude;
            }

            float tSince = (float)_fTimeSince.GetValue(_view);
            float contain = (float)_fContain.GetValue(_view);
            float suppress = (float)_fSuppress.GetValue(_view);
            float steerIn = (float)_fSteerInput.GetValue(_view);
            float curvature = (float)_fCurvature.GetValue(_view);
            float rideSpeed = _view.RideSpeed;
            float lateral = _view.RideLateral;
            float latVel = _view.RideLateralVelocity;
            float pathS = _view.RidePathDistance;

            var ci = CultureInfo.InvariantCulture;
            _sb.Clear();
            _sb.Append(_t.ToString("F3", ci)).Append(';')
               .Append(pos.x.ToString("F3", ci)).Append(';').Append(pos.y.ToString("F3", ci)).Append(';').Append(pos.z.ToString("F3", ci)).Append(';')
               .Append(vel.magnitude.ToString("F2", ci)).Append(';')
               .Append(vel.x.ToString("F2", ci)).Append(';').Append(vel.y.ToString("F2", ci)).Append(';').Append(vel.z.ToString("F2", ci)).Append(';')
               .Append(dv.ToString("F2", ci)).Append(';').Append(posSnap.ToString("F3", ci)).Append(';')
               .Append(riding ? 1 : 0).Append(';')
               .Append(rideSpeed.ToString("F2", ci)).Append(';')
               .Append(lateral.ToString("F3", ci)).Append(';').Append(latVel.ToString("F2", ci)).Append(';')
               .Append(pathS.ToString("F2", ci)).Append(';').Append(curvature.ToString("F4", ci)).Append(';')
               .Append(steerIn.ToString("F1", ci)).Append(';')
               .Append(tSince.ToString("F2", ci)).Append(';')
               .Append(contain.ToString("F2", ci)).Append(';').Append(suppress.ToString("F2", ci)).Append(';')
               .Append(_view.CornerDanger.ToString("F2", ci)); // опасность ближайшего поворота (подкраска скорости в HUD)
            _csv.WriteLine(_sb.ToString());
            // Звук езды: громкости воды и ветра раз в секунду.
            if (_t >= _nextAudioLog)
            {
                _nextAudioLog = _t + 1f;
                _events.Write($"t={_t:F1} AUDIO riding={(riding ? 1 : 0)} ragdoll={(_view.GetComponent<PlayerFlightRagdoll>() is { IsActive: true } ? 1 : 0)} v={vel.magnitude:F0}");
                foreach (var source in FindObjectsByType<AudioSource>(FindObjectsSortMode.None))
                    if (source.GetComponentInParent<RideAudio>() != null)
                        _events.Write($" {source.name}={source.volume:F2}{(source.isPlaying ? "*" : "")}");
                _events.WriteLine();
            }

            // Переходы езда↔полёт — главные события новой модели.
            if (_prevValid && riding != _prevRiding)
            {
                _events.WriteLine(riding
                    ? $"t={_t:F3} ATTACH v={vel.magnitude:F1} rideSpeed={rideSpeed:F1} lat={lateral:F2} pathS={pathS:F1}"
                    : $"t={_t:F3} DETACH v={vel.magnitude:F1} lat={lateral:F2} latVel={latVel:F2} pathS={pathS:F1} sup={suppress:F2}");
                _eventCount++;
            }

            // Пролёт сквозь горку: центр тела за шаг пересёк поверхность жёлоба с
            // посадочной стороны и остался в полёте.
            Vector3 bodyCenter = _rb.worldCenterOfMass;
            if (_prevValid && !riding && !_prevRiding)
            {
                Vector3 move = bodyCenter - _prevCenter;
                int hits = move.magnitude < 3f
                    ? Physics.RaycastNonAlloc(_prevCenter, move.normalized, _pierceHits, move.magnitude, ~0, QueryTriggerInteraction.Ignore) : 0;
                for (int i = 0; i < hits; i++)
                {
                    var slide = _pierceHits[i].collider.GetComponentInParent<WaterSlides.WaterSlideGenerator>();
                    if (slide == null)
                        continue;
                    _events.WriteLine($"t={_t:F3} PIERCE own={(slide == _view.CurrentSlide ? 1 : 0)} tSince={tSince:F2} sup={suppress:F2} n={_pierceHits[i].normal} v={vel}");
                    _eventCount++;
                    if (slide == _dropSlide && !_dropPierced)
                    {
                        _dropPierced = true;
                        _events.WriteLine($"  DROP #{_dropIndex} {DropCases[_dropIndex % 3]} пролетел");
                    }
                }
            }
            _prevCenter = bodyCenter;

            // Пинки/телепорты в ЕЗДЕ не считаем: ведение по пути задаёт скорость
            // напрямую (dv штатно большой на пристёгивании и в крутых поворотах).
            // В полёте всё по-старому — там тело свободное и рывков быть не должно.
            // Порог снапа 0.2: выравнивание наклона в полёте вращает тело вокруг
            // центра масс, и пивот (у ног) штатно смещается до ~0.15 м/шаг.
            if (_prevValid && !riding && !_prevRiding && (dv > 2.5f || posSnap > 0.2f))
            {
                _events.WriteLine(
                    $"t={_t:F3} {(posSnap > 0.04f ? "POS_SNAP" : "VEL_KICK")} dv={dv:F2} snap={posSnap:F3} " +
                    $"| lat={lateral:F2} steer={steerIn:F0} tSince={tSince:F2} cont={contain:F2} sup={suppress:F2} " +
                    $"| v: {_prevVel.x:F1},{_prevVel.y:F1},{_prevVel.z:F1} -> {vel.x:F1},{vel.y:F1},{vel.z:F1}");
                _eventCount++;
            }

            _prevVel = vel;
            _prevPos = pos;
            _prevRiding = riding;
            _prevValid = true;
            if (SteerMode == "drops")
                TickDrops();
        }
        catch (Exception e)
        {
            Fail(e.ToString());
        }
    }

    void FinishRun(string reason)
    {
        if (SteerMode == "drops")
        {
            Time.timeScale = 1f;
            for (int k = 0; k < 3; k++)
                _events?.WriteLine($"DROPS {DropCases[k]}: сел {_dropStats[k, 0]}, пролетел {_dropStats[k, 1]}, без касания {_dropStats[k, 2]}");
        }
        _events?.WriteLine($"# Конец ({reason}), событий: {_eventCount}");
        _frames?.Dispose();
        _frames = null;
        _csv?.Flush();
        _csv?.Dispose();
        _events?.Flush();
        _events?.Dispose();
        _csv = null;
        _events = null;
        Running = false;
        Finished = true;
    }

    void OnDestroy()
    {
        if (!Finished)
            FinishRun("прервано");
        RestoreProgress();
    }
}
