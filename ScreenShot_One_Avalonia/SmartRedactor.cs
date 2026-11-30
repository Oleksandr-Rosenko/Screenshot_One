using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;

namespace ScreenShot_One_Avalonia
{
    /// <summary>
    /// Розумне замилювання чутливих даних (Smart Redact): знаходить у словах OCR
    /// електронні пошти, номери банківських карток, IBAN, телефони, токени та значення після «пароль/token/cvv»,
    /// і повертає прямокутники для розмиття на полотні редактора.
    /// </summary>
    public static class SmartRedactor
    {
        private static readonly Regex EmailRegex = new(
            @"^[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex TokenPrefixRegex = new(
            @"^(ghp_|github_pat_|gho_|ghu_|sk-[a-zA-Z0-9]|sk_live_|pk_live_|AIza[0-9A-Za-z\-_]|AKIA[0-9A-Z]{12,}|eyJ[a-zA-Z0-9_\-]{10,}|xox[baprs]-|GOCSPX-)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex Card16Regex = new(
            @"^\d{16}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex IbanRegex = new(
            @"^[A-Z]{2}\d{2}[A-Z0-9]{11,30}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex PhoneWordRegex = new(
            @"^\+?[\d\-().]{10,18}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex SecretLabelRegex = new(
            @"^(password|passwd|pass|пароль|token|токен|secret|секрет|api[_\-]?key|cvv|cvc|pin)[:=]?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex KeyValueSecretRegex = new(
            @"^(password|passwd|pass|пароль|token|secret|api[_\-]?key|cvv|cvc)[:=](.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Знаходить прямокутники чутливих даних із результатів OCR (у пікселях зображення).</summary>
        public static List<Rect> FindSensitiveRegions(IReadOnlyList<OcrWordBox> words, double padding = 4)
        {
            var raw = new List<Rect>();
            if (words == null || words.Count == 0) return raw;

            // Групуємо слова в візуальні рядки (близькі по вертикалі)
            var lines = GroupIntoLines(words);

            foreach (var line in lines)
            {
                for (int i = 0; i < line.Count; i++)
                {
                    string w = line[i].Text.Trim();
                    string trimmedPunct = w.Trim(',', ';', '.', '(', ')', '[', ']', '"', '\'');
                    if (string.IsNullOrEmpty(trimmedPunct)) continue;

                    // 1. Одиночне слово: email, токен, 16 цифр картки, IBAN, телефон, key=value
                    if (IsSingleWordSensitive(trimmedPunct))
                    {
                        raw.Add(line[i].Bounds);
                        continue;
                    }

                    // 2. Значення одразу після мітки «password:», «пароль», «token:», «cvv:»
                    if (SecretLabelRegex.IsMatch(w) && i + 1 < line.Count)
                    {
                        string next = line[i + 1].Text.Trim();
                        if (!string.IsNullOrEmpty(next) && next != ":" && next != "=")
                        {
                            raw.Add(line[i + 1].Bounds);
                            i++;
                            continue;
                        }
                        if ((next == ":" || next == "=") && i + 2 < line.Count)
                        {
                            raw.Add(line[i + 2].Bounds);
                            i += 2;
                            continue;
                        }
                    }

                    // 3. Номер картки з 4 груп по 4 цифри: «4149 4991 1234 5678»
                    if (i + 3 < line.Count && IsFourDigits(line[i].Text) && IsFourDigits(line[i + 1].Text)
                        && IsFourDigits(line[i + 2].Text) && IsFourDigits(line[i + 3].Text))
                    {
                        raw.Add(UnionRange(line, i, i + 3));
                        i += 3;
                        continue;
                    }

                    // 4. IBAN з пробілами (наприклад «UA21 3223 1300 ...»)
                    if (Regex.IsMatch(trimmedPunct, @"^[A-Z]{2}\d{2}$"))
                    {
                        string combined = trimmedPunct;
                        int end = i;
                        for (int j = i + 1; j < line.Count && j <= i + 8; j++)
                        {
                            string part = line[j].Text.Trim();
                            if (!Regex.IsMatch(part, @"^[A-Z0-9]{2,6}$")) break;
                            combined += part;
                            end = j;
                            if (combined.Length >= 29) break;
                        }
                        if (IbanRegex.IsMatch(combined))
                        {
                            raw.Add(UnionRange(line, i, end));
                            i = end;
                            continue;
                        }
                    }

                    // 5. Телефон із пробілами: «+380 67 123 45 67» або «(067) 123-45-67»
                    if (trimmedPunct.StartsWith('+') || trimmedPunct.StartsWith('(') || (trimmedPunct.Length >= 3 && trimmedPunct.All(char.IsDigit)))
                    {
                        string digits = ExtractDigits(trimmedPunct);
                        int end = i;
                        for (int j = i + 1; j < line.Count && j <= i + 5; j++)
                        {
                            string p = line[j].Text.Trim();
                            if (!p.All(c => char.IsDigit(c) || c == '-' || c == '(' || c == ')')) break;
                            string d = ExtractDigits(p);
                            if (d.Length == 0) break;
                            digits += d;
                            end = j;
                            if (digits.Length >= 13) break;
                        }
                        if (end > i && digits.Length is >= 10 and <= 15 && (trimmedPunct.StartsWith('+') || trimmedPunct.StartsWith('(') || digits.StartsWith("380") || digits.StartsWith("0")))
                        {
                            raw.Add(UnionRange(line, i, end));
                            i = end;
                        }
                    }
                }
            }

            if (raw.Count == 0) return raw;

            // Додаємо відступи і зливаємо прямокутники, що перекриваються
            var padded = raw.Select(r => r.Inflate(padding)).ToList();
            return MergeOverlapping(padded);
        }

        private static bool IsSingleWordSensitive(string word)
        {
            if (EmailRegex.IsMatch(word)) return true;
            if (TokenPrefixRegex.IsMatch(word)) return true;
            if (KeyValueSecretRegex.IsMatch(word)) return true;

            string digitsOnly = ExtractDigits(word);
            if (word.All(c => char.IsDigit(c) || c == '-') && Card16Regex.IsMatch(digitsOnly)) return true;

            string upper = word.Replace("-", "").ToUpperInvariant();
            if (IbanRegex.IsMatch(upper)) return true;

            if (PhoneWordRegex.IsMatch(word) && digitsOnly.Length is >= 10 and <= 15) return true;

            return false;
        }

        private static bool IsFourDigits(string s)
        {
            s = s.Trim();
            return s.Length == 4 && s.All(char.IsDigit);
        }

        private static string ExtractDigits(string s) => new(s.Where(char.IsDigit).ToArray());

        private static Rect UnionRange(List<OcrWordBox> line, int start, int end)
        {
            Rect r = line[start].Bounds;
            for (int k = start + 1; k <= end; k++) r = r.Union(line[k].Bounds);
            return r;
        }

        private static List<List<OcrWordBox>> GroupIntoLines(IReadOnlyList<OcrWordBox> words)
        {
            var sorted = words.OrderBy(w => w.Bounds.Center.Y).ThenBy(w => w.Bounds.X).ToList();
            var lines = new List<List<OcrWordBox>>();
            foreach (var word in sorted)
            {
                var line = lines.FirstOrDefault(l =>
                {
                    var first = l[0].Bounds;
                    double tol = Math.Max(first.Height, word.Bounds.Height) * 0.6;
                    return Math.Abs(first.Center.Y - word.Bounds.Center.Y) <= tol;
                });
                if (line != null) line.Add(word);
                else lines.Add(new List<OcrWordBox> { word });
            }
            foreach (var line in lines) line.Sort((a, b) => a.Bounds.X.CompareTo(b.Bounds.X));
            return lines;
        }

        private static List<Rect> MergeOverlapping(List<Rect> rects)
        {
            var result = new List<Rect>();
            foreach (var r in rects)
            {
                int idx = result.FindIndex(existing => existing.Intersects(r));
                if (idx >= 0) result[idx] = result[idx].Union(r);
                else result.Add(r);
            }
            return result;
        }
    }
}
