using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace RAIISharp.Tests
{
    /// <summary>Assertion helpers for analyzer tests.</summary>
    internal static class Verify
    {
        /// <summary>
        /// Asserts that the analyzer reports exactly the expected diagnostics, written as
        /// <c>"RAII0003@12"</c> (rule id at 1-based line).
        /// </summary>
        public static async Task DiagnosticsAsync(string source, params string[] expected)
        {
            var diagnostics = await AnalyzerHarness.AnalyzeAsync(source);

            var actual = diagnostics
                .OrderBy(d => d.Location.SourceSpan.Start)
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .Select(d => d.Id + "@" + (d.Location.GetLineSpan().StartLinePosition.Line + 1))
                .ToArray();

            var details = string.Join(
                Environment.NewLine,
                diagnostics
                    .OrderBy(d => d.Location.SourceSpan.Start)
                    .Select(d => d.ToString()));

            Assert.True(
                expected.SequenceEqual(actual, StringComparer.Ordinal),
                "Expected: [" + string.Join(", ", expected) + "]"
                + Environment.NewLine
                + "Actual:   [" + string.Join(", ", actual) + "]"
                + Environment.NewLine
                + details);
        }
    }
}
