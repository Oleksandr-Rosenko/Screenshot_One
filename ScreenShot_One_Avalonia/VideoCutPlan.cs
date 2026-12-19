using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ScreenShot_One_Avalonia
{
    /// <summary>
    /// Чернетка вирізок відео (3.5.0): кілька фрагментів вирізаються до збереження, файл міняється лише
    /// при «Застосувати» — одним проходом ffmpeg. Без UI — щоб покрити тестами.
    /// Час — у мілісекундах; вирізки відсортовані, не перетинаються (суміжні й накладені зливаються).
    /// </summary>
    public sealed class VideoCutPlan
    {
        /// <summary>Найкоротша вирізка й найкоротший результат — щоб випадковий клік не дав «порожнє» відео.</summary>
        public const double MinPieceMs = 100;

        private readonly List<(double Start, double End)> _cuts = new();
        private readonly Stack<List<(double Start, double End)>> _undo = new();

        public double DurationMs { get; private set; }
        public IReadOnlyList<(double Start, double End)> Cuts => _cuts;
        public bool HasCuts => _cuts.Count > 0;
        public bool CanUndo => _undo.Count > 0;

        /// <summary>Подія: змінився список вирізок (шкала й підсумок перемальовуються).</summary>
        public event Action? Changed;

        /// <summary>Нове відео (або щойно застосовані вирізки): чиста чернетка.</summary>
        public void Reset(double durationMs)
        {
            DurationMs = Math.Max(0, durationMs);
            _cuts.Clear();
            _undo.Clear();
            Changed?.Invoke();
        }

        public double RemovedMs => _cuts.Sum(c => c.End - c.Start);
        public double ResultDurationMs => Math.Max(0, DurationMs - RemovedMs);

        /// <summary>Вирізати фрагмент. false — замалий або від відео нічого б не лишилось.</summary>
        public bool AddCut(double startMs, double endMs) => Apply(new[] { (startMs, endMs) });

        /// <summary>«Обрізати краї»: вирізати все до початку й після кінця виділення.</summary>
        public bool TrimEdges(double startMs, double endMs)
        {
            var pieces = new List<(double, double)>();
            if (startMs > MinPieceMs / 2) pieces.Add((0, startMs));
            if (endMs < DurationMs - MinPieceMs / 2) pieces.Add((endMs, DurationMs));
            return pieces.Count > 0 && Apply(pieces);
        }

        /// <summary>Повернути одну вирізку (хрестик на «пігулці»).</summary>
        public bool RemoveCut(int index)
        {
            if (index < 0 || index >= _cuts.Count) return false;
            _undo.Push(new List<(double, double)>(_cuts));
            _cuts.RemoveAt(index);
            Changed?.Invoke();
            return true;
        }

        /// <summary>Скасувати останню дію (Ctrl+Z).</summary>
        public bool Undo()
        {
            if (_undo.Count == 0) return false;
            _cuts.Clear();
            _cuts.AddRange(_undo.Pop());
            Changed?.Invoke();
            return true;
        }

        private bool Apply(IEnumerable<(double Start, double End)> pieces)
        {
            var next = new List<(double Start, double End)>(_cuts);
            foreach (var (s0, e0) in pieces)
            {
                double s = Math.Clamp(Math.Min(s0, e0), 0, DurationMs), e = Math.Clamp(Math.Max(s0, e0), 0, DurationMs);
                if (e - s < MinPieceMs) continue;
                next.Add((s, e));
            }
            next = Merge(next);
            double removed = next.Sum(c => c.End - c.Start);
            if (DurationMs - removed < MinPieceMs * 5) return false; // хоч пів секунди відео має лишитись
            if (next.SequenceEqual(_cuts)) return false;
            _undo.Push(new List<(double, double)>(_cuts));
            _cuts.Clear();
            _cuts.AddRange(next);
            Changed?.Invoke();
            return true;
        }

        private static List<(double Start, double End)> Merge(List<(double Start, double End)> list)
        {
            var result = new List<(double Start, double End)>();
            foreach (var c in list.OrderBy(c => c.Start))
            {
                if (result.Count > 0 && c.Start <= result[^1].End + 1)
                    result[^1] = (result[^1].Start, Math.Max(result[^1].End, c.End));
                else
                    result.Add(c);
            }
            return result;
        }

        /// <summary>Шматки, що лишаються, — у порядку відтворення.</summary>
        public List<(double Start, double End)> KeptSegments()
        {
            var kept = new List<(double Start, double End)>();
            double pos = 0;
            foreach (var (s, e) in _cuts)
            {
                if (s - pos >= 1) kept.Add((pos, s));
                pos = e;
            }
            if (DurationMs - pos >= 1) kept.Add((pos, DurationMs));
            return kept;
        }

        /// <summary>Перегляд результату: якщо кадр усередині вирізки — куди перескочити (кінець вирізки), інакше null.</summary>
        public double? SkipTarget(double positionMs)
        {
            foreach (var (s, e) in _cuts)
                if (positionMs >= s && positionMs < e - 1) return e;
            return null;
        }

        /// <summary>
        /// Аргументи ffmpeg: залишені шматки склеюються одним filter_complex (trim/atrim + concat).
        /// Так однаково працює і один шматок («обрізати краї»), і будь-яка кількість вирізок з середини.
        /// </summary>
        public static string BuildFfmpegArgs(string input, string output, IReadOnlyList<(double Start, double End)> kept, bool hasAudio)
        {
            static string S(double ms) => (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            var filter = new StringBuilder();
            var inputs = new StringBuilder();
            for (int i = 0; i < kept.Count; i++)
            {
                var (s, e) = kept[i];
                filter.Append($"[0:v]trim=start={S(s)}:end={S(e)},setpts=PTS-STARTPTS[v{i}];");
                if (hasAudio) filter.Append($"[0:a]atrim=start={S(s)}:end={S(e)},asetpts=PTS-STARTPTS[a{i}];");
                inputs.Append(hasAudio ? $"[v{i}][a{i}]" : $"[v{i}]");
            }
            filter.Append(inputs).Append($"concat=n={kept.Count}:v=1:a={(hasAudio ? 1 : 0)}[v]");
            if (hasAudio) filter.Append("[a]");
            string map = hasAudio ? "-map \"[v]\" -map \"[a]\" -c:a aac" : "-map \"[v]\"";
            // -progress pipe:1 — рядки «out_time=…» у stdout: редактор показує відсоток (довге відео ріжеться хвилину й довше)
            return $"-y -nostats -progress pipe:1 -i \"{input}\" -filter_complex \"{filter}\" {map} -c:v libx264 -preset veryfast -crf 18 \"{output}\"";
        }

        /// <summary>«00:12.0» — для «пігулок» і підписів.</summary>
        public static string Format(double ms)
        {
            var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
        }
    }
}
