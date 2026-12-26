using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

// Проверка разбора касаний без телефона: сценарии по 10 мс, экран 1000 px.
// Отчёт — AgentBridge/finger_check.txt.
public static class FingerGesturesCheck
{
    static readonly StringBuilder Report = new();
    static int _failed;

    class Sim
    {
        public readonly FingerGestures G = new();
        public readonly Dictionary<int, float> Down = new();
        public int Jumps;
        float _time;

        public void Run(float seconds)
        {
            for (int i = 0, n = Mathf.RoundToInt(seconds * 100f); i < n; i++)
            {
                var list = new List<FingerGestures.Finger>();
                foreach (var pair in Down)
                    list.Add(new FingerGestures.Finger { Id = pair.Key, Position = new Vector2(pair.Value, 500f) });
                if (G.Process(list, _time, 1000f, 0.7f, 40f))
                    Jumps++;
                _time += 0.01f;
            }
        }
    }

    [MenuItem("Water Slides/Check Finger Gestures")]
    public static void Check()
    {
        Report.Clear();
        _failed = 0;

        var s = new Sim();
        s.Down[1] = 900f; s.Run(0.08f);
        Expect("тап у края не двигает руль", s.G.Target == 0f);
        s.Down.Clear(); s.Run(0.02f);
        Expect("тап у края — прыжок", s.Jumps == 1 && s.G.Target == 0f);
        s.Down[2] = 900f; s.Run(0.16f); s.Down.Clear(); s.Run(0.02f);
        Expect("тап 0.16 с — прыжок, руль вернулся", s.Jumps == 2 && s.G.Target == 0f);
        s.Down[3] = 850f; s.Run(0.4f);
        Expect("удержание — руль у пальца", Mathf.Approximately(s.G.Target, 1f) && s.G.Steering);
        s.Down.Clear(); s.Run(0.02f);
        Expect("отпустил после удержания — не прыжок", s.Jumps == 2);

        s = new Sim();
        s.Down[1] = 325f; s.Run(0.3f);
        s.Down[2] = 900f; s.Run(0.1f);
        Expect("второй палец: руль и тормоз не тронуты", Mathf.Approximately(s.G.Target, -0.5f) && !s.G.Brake);
        s.Down.Remove(2); s.Run(0.02f);
        Expect("тап вторым — прыжок, руль держится", s.Jumps == 1 && Mathf.Approximately(s.G.Target, -0.5f) && s.G.Steering);
        s.Down[3] = 900f; s.Run(0.4f);
        Expect("удержание второго — тормоз", s.G.Brake && s.Jumps == 1);
        s.Down.Remove(1); s.Run(0.3f);
        Expect("первый отпущен: руль не прыгнул ко второму", Mathf.Approximately(s.G.Target, -0.5f) && !s.G.Steering && s.G.Brake);
        s.Down[4] = 500f; s.Run(0.3f);
        Expect("новый палец снова рулит, тормоз держится", Mathf.Approximately(s.G.Target, 0f) && s.G.Steering && s.G.Brake);
        s.Down.Clear(); s.Run(0.02f);
        Expect("всё отпущено", s.Jumps == 1 && !s.G.Brake && !s.G.Steering);

        s = new Sim();
        s.Down[1] = 500f; s.Run(0.03f); s.Down[1] = 520f; s.Run(0.03f); s.Down.Clear(); s.Run(0.02f);
        Expect("дрожание пальца не отменяет прыжок", s.Jumps == 1);
        s.Down[2] = 500f; s.Run(0.03f); s.Down[2] = 600f; s.Run(0.03f);
        Expect("сдвиг пальца рулит сразу", s.G.Target > 0.2f);
        s.Down.Clear(); s.Run(0.02f);
        Expect("смахивание — не прыжок", s.Jumps == 1);

        Report.AppendLine(_failed == 0 ? "OK" : "FAILED: " + _failed);
        File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), "AgentBridge", "finger_check.txt"), Report.ToString());
        if (_failed == 0) Debug.Log("Finger gestures: OK");
        else Debug.LogError("Finger gestures:\n" + Report);
    }

    static void Expect(string name, bool ok)
    {
        if (!ok) _failed++;
        Report.AppendLine((ok ? "+ " : "- ") + name);
    }
}
