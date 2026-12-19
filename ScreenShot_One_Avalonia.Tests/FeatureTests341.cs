using ScreenShot_One_Avalonia;
using Xunit;

namespace ScreenShot_One_Avalonia.Tests
{
    /// <summary>Тести 3.4.1: розумне замилювання на Mac — слова з координатами від ocr-helper --words.</summary>
    public class FeatureTests341
    {
        [Fact]
        public void MacWords_AreParsed_AndRedacted()
        {
            // Формат ocr-helper --words: «x\ty\tw\th\tслово», крапка як десятковий роздільник, слово може мати пробіли по краях
            string output = "30.0\t50.0\t140.5\t40.0\tEmail:\n180.0\t50.0\t520.0\t40.0\ttest.user@example.com\r\n\nзіпсований рядок\n1\t2\t3\n";
            var words = OcrService.ParseMacWords(output);
            Assert.Equal(2, words.Count);
            Assert.Equal("test.user@example.com", words[1].Text);
            Assert.Equal(180.0, words[1].Bounds.X);
            Assert.Equal(520.0, words[1].Bounds.Width);

            var regions = SmartRedactor.FindSensitiveRegions(words);
            Assert.Single(regions);
            Assert.True(regions[0].X <= 180 && regions[0].Right >= 700); // пошта прихована, «Email:» — ні
        }
    }
}
