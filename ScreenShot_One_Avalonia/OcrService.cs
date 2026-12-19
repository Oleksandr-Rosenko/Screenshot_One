using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;

namespace ScreenShot_One_Avalonia
{
    /// <summary>Одне розпізнане слово з його прямокутником у координатах оригінального зображення.</summary>
    public readonly record struct OcrWordBox(string Text, Rect Bounds);

    /// <summary>
    /// Розпізнавання тексту на зображенні системними засобами, без інтернету:
    /// Windows — Windows.Media.Ocr (мова з налаштувань Windows / uk-UA, інакше англійська);
    /// macOS — Vision через допоміжну утиліту ocr-helper усередині .app (див. MacHelpers/ocr.swift).
    /// </summary>
    public static class OcrService
    {
        public const string UkrainianOcrCapability = "Language.OCR~~~uk-UA~0.0.1.0";

        /// <summary>Повертає розпізнаний текст (рядки через \n) або порожній рядок. Кидає OcrUnavailableException, якщо OCR недоступний.</summary>
        public static Task<string> RecognizeAsync(Bitmap bitmap)
        {
#if WINDOWS
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
                return RecognizeWindowsAsync(bitmap);
#endif
            if (OperatingSystem.IsMacOS())
                return RecognizeMacAsync(bitmap);

            throw new OcrUnavailableException(Loc.T("Ocr_Unsupported"));
        }

        /// <summary>Повертає список слів із координатами в пікселях оригінального зображення (для розумного замилювання).</summary>
        public static Task<IReadOnlyList<OcrWordBox>> RecognizeWordsAsync(Bitmap bitmap)
        {
#if WINDOWS
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
                return RecognizeWindowsWordsAsync(bitmap);
#endif
            // macOS (3.4.1): Vision через ocr-helper --words. Раніше тут був порожній список — і кнопка
            // «Приховати чутливі дані» на Mac завжди казала «нічого не знайдено»
            if (OperatingSystem.IsMacOS())
                return RecognizeMacWordsAsync(bitmap);
            throw new OcrUnavailableException(Loc.T("Ocr_Unsupported"));
        }

        /// <summary>Список встановлених мов Windows OCR (порожній на інших ОС).</summary>
        public static IReadOnlyList<(string Tag, string DisplayName)> GetAvailableWindowsLanguages()
        {
#if WINDOWS
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
            {
                try
                {
                    return Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages
                        .Select(l => (l.LanguageTag, string.IsNullOrWhiteSpace(l.NativeName) ? l.DisplayName : l.NativeName))
                        .ToList();
                }
                catch (Exception ex) { AppLog.Warn(ex); }
            }
#endif
            return Array.Empty<(string, string)>();
        }

        /// <summary>true, якщо на Windows встановлено український пакет OCR (uk-UA).</summary>
        public static bool HasUkrainianOcr() =>
            GetAvailableWindowsLanguages().Any(l => l.Tag.StartsWith("uk", StringComparison.OrdinalIgnoreCase));

        /// <summary>Відкриває системні налаштування мов Windows для встановлення мовних пакетів OCR.</summary>
        public static void OpenWindowsLanguageSettings()
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true });
            }
            catch (Exception ex) { AppLog.Warn(ex); }
        }

        /// <summary>
        /// Запускає встановлення українського пакета Windows OCR (Language.OCR~~~uk-UA~0.0.1.0) через PowerShell із запитом прав адміністратора (UAC).
        /// Повертає true, якщо команда завершилася успішно.
        /// </summary>
        public static async Task<bool> InstallUkrainianOcrPackAsync()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"Add-WindowsCapability -Online -Name '{UkrainianOcrCapability}'\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Normal
                };
                using var proc = Process.Start(psi);
                if (proc == null) return false;
                await proc.WaitForExitAsync().ConfigureAwait(false);
                return proc.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // Користувач скасував запит UAC
                AppLog.Write("[OCR] Встановлення українського пакета скасовано користувачем (UAC)");
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Встановлення українського пакета OCR");
                return false;
            }
        }

        /// <summary>Нормалізує результат: обрізає пробіли в кінці рядків і порожні рядки на краях.</summary>
        public static string CleanUp(string text)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()).ToList();
            while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
            while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            return string.Join(Environment.NewLine, lines);
        }

        private static byte[] ReadBgra(Bitmap bitmap, out int width, out int height)
        {
            width = bitmap.PixelSize.Width;
            height = bitmap.PixelSize.Height;

            // Гарантуємо формат BGRA: нестандартні формати спершу малюємо в RenderTargetBitmap
            Bitmap source = bitmap;
            RenderTargetBitmap? converted = null;
            if (bitmap.Format != Avalonia.Platform.PixelFormat.Bgra8888)
            {
                converted = new RenderTargetBitmap(bitmap.PixelSize, bitmap.Dpi);
                using (var dc = converted.CreateDrawingContext())
                    dc.DrawImage(bitmap, new Rect(bitmap.Size));
                source = converted;
            }

            var bytes = new byte[width * height * 4];
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                source.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(), bytes.Length, width * 4);
            }
            finally
            {
                handle.Free();
                converted?.Dispose();
            }
            return bytes;
        }

#if WINDOWS
        [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.10240")]
        private static Windows.Media.Ocr.OcrEngine? CreateWindowsEngine()
        {
            // Якщо мова інтерфейсу українська і встановлений пакет uk-UA — надаємо йому пріоритет (він розпізнає і кирилицю, і латиницю)
            if (string.Equals(Loc.Current, "uk", StringComparison.OrdinalIgnoreCase))
            {
                var uk = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("uk-UA"));
                if (uk != null) return uk;
            }

            return Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages()
                   ?? Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("uk-UA"))
                   ?? Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
                   ?? Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages
                       .Select(Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage)
                       .FirstOrDefault(e => e != null);
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.10240")]
        private static async Task<(Windows.Media.Ocr.OcrResult Result, double ScaleFactor)> RunWindowsOcrCoreAsync(Bitmap bitmap)
        {
            var engine = CreateWindowsEngine();
            if (engine == null)
                throw new OcrUnavailableException(Loc.T("Ocr_NoWindowsLanguage"));

            // Дрібний текст розпізнається краще, якщо зображення збільшити
            Bitmap input = bitmap;
            int max = (int)Windows.Media.Ocr.OcrEngine.MaxImageDimension;
            int w = bitmap.PixelSize.Width, h = bitmap.PixelSize.Height;
            bool scaled = false;
            double scaleFactor = 1.0;
            if (w * 2 <= max && h * 2 <= max && (long)w * h < 1_500_000)
            {
                input = BitmapPixels.Scale(bitmap, new PixelSize(w * 2, h * 2), BitmapInterpolationMode.HighQuality);
                scaled = true;
                scaleFactor = 2.0;
            }
            else if (w > max || h > max)
            {
                double k = Math.Min(max / (double)w, max / (double)h);
                int nw = Math.Max(1, (int)(w * k));
                int nh = Math.Max(1, (int)(h * k));
                input = BitmapPixels.Scale(bitmap, new PixelSize(nw, nh), BitmapInterpolationMode.HighQuality);
                scaled = true;
                scaleFactor = nw / (double)Math.Max(1, w);
            }

            try
            {
                byte[] pixels = ReadBgra(input, out int pw, out int ph);
                using var soft = new Windows.Graphics.Imaging.SoftwareBitmap(
                    Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, pw, ph, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
                soft.CopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));

                // Тайм-аут: системний OCR не повинен підвісити програму назавжди
                var result = await engine.RecognizeAsync(soft).AsTask().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                return (result, scaleFactor);
            }
            finally
            {
                if (scaled) input.Dispose();
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.10240")]
        private static async Task<string> RecognizeWindowsAsync(Bitmap bitmap)
        {
            var (result, _) = await RunWindowsOcrCoreAsync(bitmap).ConfigureAwait(false);
            return CleanUp(string.Join("\n", result.Lines.Select(l => l.Text)));
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.10240")]
        private static async Task<IReadOnlyList<OcrWordBox>> RecognizeWindowsWordsAsync(Bitmap bitmap)
        {
            var (result, scale) = await RunWindowsOcrCoreAsync(bitmap).ConfigureAwait(false);
            var list = new List<OcrWordBox>();
            foreach (var line in result.Lines)
            {
                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    list.Add(new OcrWordBox(
                        word.Text,
                        new Rect(r.X / scale, r.Y / scale, r.Width / scale, r.Height / scale)));
                }
            }
            return list;
        }
#endif

        private static string? FindMacHelper()
        {
            string[] candidates =
            {
                Path.Combine(AppContext.BaseDirectory, "ocr-helper"),
                Path.Combine(AppContext.BaseDirectory, "..", "MacOS", "ocr-helper"),
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        private static async Task<string> RecognizeMacAsync(Bitmap bitmap) =>
            CleanUp(await RunMacHelperAsync(bitmap, words: false).ConfigureAwait(false));

        private static async Task<IReadOnlyList<OcrWordBox>> RecognizeMacWordsAsync(Bitmap bitmap) =>
            ParseMacWords(await RunMacHelperAsync(bitmap, words: true).ConfigureAwait(false));

        /// <summary>Рядки «x\ty\tw\th\tслово» від ocr-helper --words → слова з прямокутниками (публічний для тестів).</summary>
        public static IReadOnlyList<OcrWordBox> ParseMacWords(string output)
        {
            var result = new List<OcrWordBox>();
            foreach (var line in output.Split('\n'))
            {
                var parts = line.TrimEnd('\r').Split('\t', 5);
                if (parts.Length < 5 || parts[4].Trim().Length == 0) continue;
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var ns = System.Globalization.NumberStyles.Float;
                if (double.TryParse(parts[0], ns, ci, out double x) && double.TryParse(parts[1], ns, ci, out double y)
                    && double.TryParse(parts[2], ns, ci, out double w) && double.TryParse(parts[3], ns, ci, out double h))
                    result.Add(new OcrWordBox(parts[4].Trim(), new Rect(x, y, w, h)));
            }
            return result;
        }

        private static async Task<string> RunMacHelperAsync(Bitmap bitmap, bool words)
        {
            string? helper = FindMacHelper();
            if (helper == null)
                throw new OcrUnavailableException(Loc.T("Ocr_HelperMissing"));

            string tempPath = Path.Combine(Path.GetTempPath(), $"ocr_{Guid.NewGuid():N}.png");
            try
            {
                using (var fs = File.Create(tempPath)) bitmap.Save(fs, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);

                var psi = new ProcessStartInfo
                {
                    FileName = helper,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8
                };
                if (words) psi.ArgumentList.Add("--words");
                psi.ArgumentList.Add(tempPath);

                using var proc = Process.Start(psi) ?? throw new OcrUnavailableException(Loc.T("Ocr_HelperStartFailed"));
                var stdout = proc.StandardOutput.ReadToEndAsync();
                var stderr = proc.StandardError.ReadToEndAsync();
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);

                if (proc.ExitCode != 0)
                    throw new InvalidOperationException($"ocr-helper exited with code {proc.ExitCode}: {await stderr.ConfigureAwait(false)}");

                return await stdout.ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (Exception ex) { AppLog.Warn(ex); }
            }
        }
    }

    public sealed class OcrUnavailableException : Exception
    {
        public OcrUnavailableException(string message) : base(message) { }
    }
}
