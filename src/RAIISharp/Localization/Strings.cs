using System;
using System.Globalization;
using System.Resources;
using Microsoft.CodeAnalysis;

namespace RAIISharp.Localization
{
    /// <summary>
    /// Access to the diagnostic text in every supported language.
    /// </summary>
    /// <remarks>
    /// The strings live in <c>Strings.resx</c> plus one satellite per language, and are handed to
    /// Roslyn as <see cref="LocalizableResourceString"/> so the IDE and the compiler render them in
    /// the language they are already running in. Nothing is cached here: Roslyn resolves the text
    /// when a diagnostic is displayed, which keeps the analyzer independent of the process culture.
    /// </remarks>
    internal static class Strings
    {
        internal const string LevelOwner = "Level.Owner";

        internal const string LevelRef = "Level.Ref";

        internal const string LevelReadOnlyRef = "Level.ReadOnlyRef";

        private const string ResourceName = "RAIISharp.Localization.Strings";

        private static readonly ResourceManager Manager =
            new ResourceManager(ResourceName, typeof(Strings).Assembly);

        /// <summary>Creates text that is resolved in the display language when it is rendered.</summary>
        internal static LocalizableString Localize(string key) =>
            new LocalizableResourceString(key, Manager, typeof(Strings));

        /// <summary>Text of a key in a specific language; used where a message embeds a level name.</summary>
        internal static string Get(string key, CultureInfo? culture = null) =>
            Manager.GetString(key, culture) ?? key;
    }
}
