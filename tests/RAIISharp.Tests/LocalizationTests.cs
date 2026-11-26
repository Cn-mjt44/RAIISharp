using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using RAIISharp.Localization;
using Xunit;

namespace RAIISharp.Tests
{
    /// <summary>Diagnostic text follows the language the analyzer is running in.</summary>
    public sealed class LocalizationTests
    {
        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

        private static readonly CultureInfo SimplifiedChinese = CultureInfo.GetCultureInfo("zh-Hans");

        private const string LeakSource = """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var value = new SD();
                    value.Use();
                }
            }
            """;

        [Fact]
        public async Task ReportedMessageUsesTheRequestedLanguage()
        {
            var diagnostic = Assert.Single(await AnalyzerHarness.AnalyzeAsync(LeakSource));

            Assert.Equal("RAII0003", diagnostic.Id);
            Assert.Equal(
                "Owned value 'value' is neither disposed nor transferred before it goes out of scope",
                diagnostic.GetMessage(English));
            Assert.Equal(
                "持有值 'value' 在离开作用域前既未释放也未转移",
                diagnostic.GetMessage(SimplifiedChinese));
        }

        [Fact]
        public void TitleAndDescriptionAreLocalized()
        {
            var descriptor = Descriptors().Single(d => d.Id == "RAII0003");

            Assert.Equal("Owned value leaks", descriptor.Title.ToString(English));
            Assert.Equal("持有值发生泄漏", descriptor.Title.ToString(SimplifiedChinese));
            Assert.NotEqual(
                descriptor.Description.ToString(English),
                descriptor.Description.ToString(SimplifiedChinese));
        }

        [Fact]
        public void EveryDescriptorIsTranslatedIntoBothLanguages()
        {
            foreach (var descriptor in Descriptors())
            {
                var english = Text(descriptor, English);
                var chinese = Text(descriptor, SimplifiedChinese);

                foreach (var part in new[] { english, chinese })
                {
                    Assert.False(string.IsNullOrWhiteSpace(part.Title), descriptor.Id + " has an empty title");
                    Assert.False(string.IsNullOrWhiteSpace(part.Message), descriptor.Id + " has an empty message");
                    Assert.False(string.IsNullOrWhiteSpace(part.Description), descriptor.Id + " has an empty description");
                }

                Assert.False(string.IsNullOrEmpty(english.Message), descriptor.Id + " message");
                Assert.NotEqual(english.Title, chinese.Title);
                Assert.NotEqual(english.Message, chinese.Message);
                Assert.NotEqual(english.Description, chinese.Description);
            }
        }

        [Fact]
        public void MessagePlaceholdersSurviveLocalization()
        {
            foreach (var descriptor in Descriptors())
            {
                foreach (var culture in new[] { English, SimplifiedChinese })
                {
                    var formatted = string.Format(culture, descriptor.MessageFormat.ToString(culture), "name", "reference", "read-only reference");

                    Assert.Contains("name", formatted);
                    Assert.DoesNotContain("{", formatted);
                }
            }
        }

        [Theory]
        [InlineData("Level.Owner", "owner", "持有")]
        [InlineData("Level.Ref", "reference", "引用")]
        [InlineData("Level.ReadOnlyRef", "read-only reference", "只读引用")]
        public void LevelNamesAreTranslated(string key, string english, string chinese)
        {
            Assert.Equal(english, Strings.Get(key, English));
            Assert.Equal(chinese, Strings.Get(key, SimplifiedChinese));
        }

        [Fact]
        public void UnknownLanguageFallsBackToEnglish()
        {
            Assert.Equal(Strings.Get("Level.Owner", English), Strings.Get("Level.Owner", CultureInfo.GetCultureInfo("fr-FR")));
        }

        private static System.Collections.Immutable.ImmutableArray<Microsoft.CodeAnalysis.DiagnosticDescriptor> Descriptors() =>
            new DisposableOwnershipAnalyzer().SupportedDiagnostics;

        private static (string Title, string Message, string Description) Text(
            Microsoft.CodeAnalysis.DiagnosticDescriptor descriptor,
            CultureInfo culture) =>
            (descriptor.Title.ToString(culture), descriptor.MessageFormat.ToString(culture), descriptor.Description.ToString(culture));
    }
}
