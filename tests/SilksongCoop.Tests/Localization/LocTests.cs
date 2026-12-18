using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SilksongCoop.Core.Localization;
using Xunit;

namespace SilksongCoop.Tests.Localization
{
    public class LocTests
    {
        [Fact]
        public void Translate_English_ReturnsSource()
        {
            Assert.Equal("HOST", Loc.Translate(CoopLanguage.English, "HOST"));
        }

        [Fact]
        public void Translate_Russian_ReturnsTranslation()
        {
            Assert.Equal("ХОСТ", Loc.Translate(CoopLanguage.Russian, "HOST"));
        }

        [Fact]
        public void Translate_UnknownKey_FallsBackToEnglish()
        {
            const string key = "This key does not exist";

            Assert.Equal(key, Loc.Translate(CoopLanguage.Russian, key));
        }

        [Fact]
        public void Translate_FormatsPlaceholdersInBothLanguages()
        {
            Assert.Equal(
                "<b>Role:</b>  Host",
                Loc.Translate(CoopLanguage.English, "<b>Role:</b>  {0}", "Host"));
            Assert.Equal(
                "<b>Роль:</b>  Хост",
                Loc.Translate(CoopLanguage.Russian, "<b>Role:</b>  {0}", "Хост"));
        }

        [Fact]
        public void Translate_UsesInvariantCultureForNumbers()
        {
            // The UI passes formatted values (ms, Hz); a comma decimal separator from
            // the OS locale would make the diagnostics line harder to read.
            Assert.Equal(
                "Interp 50.0 ms",
                Loc.Translate(CoopLanguage.English, "Interp {0:F1} ms", 50.0));
        }

        [Fact]
        public void Translate_ExtraArguments_AreIgnored()
        {
            // A translation without placeholders must tolerate a caller that passes
            // formatting arguments; string.Format ignores extras instead of throwing.
            Assert.Equal(
                "ХОСТ",
                Loc.Translate(CoopLanguage.Russian, "HOST", 1));
        }

        [Fact]
        public void Translate_NullOrEmpty_ReturnsEmpty()
        {
            Assert.Equal(string.Empty, Loc.Translate(CoopLanguage.English, null));
            Assert.Equal(string.Empty, Loc.Translate(CoopLanguage.Russian, string.Empty));
        }

        [Fact]
        public void Resolve_Auto_UsesSystemLanguage()
        {
            Assert.Equal(CoopLanguage.Russian, Loc.Resolve(CoopLanguage.Auto, systemIsRussian: true));
            Assert.Equal(CoopLanguage.English, Loc.Resolve(CoopLanguage.Auto, systemIsRussian: false));
        }

        [Fact]
        public void Resolve_ExplicitChoice_OverridesSystemLanguage()
        {
            Assert.Equal(CoopLanguage.English, Loc.Resolve(CoopLanguage.English, systemIsRussian: true));
            Assert.Equal(CoopLanguage.Russian, Loc.Resolve(CoopLanguage.Russian, systemIsRussian: false));
        }

        [Fact]
        public void EmbeddedCatalog_HasUniqueKeysAndCompatiblePlaceholders()
        {
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream(Loc.RussianResourceName);
            Assert.NotNull(stream);
            var entries = XDocument.Load(stream!).Root!.Elements("text").ToArray();
            Assert.NotEmpty(entries);
            var keys = entries.Select(entry => (string?)entry.Attribute("key")).ToArray();
            Assert.Equal(keys.Length, keys.Distinct().Count());

            foreach (var entry in entries)
            {
                var key = (string?)entry.Attribute("key");
                Assert.False(string.IsNullOrWhiteSpace(key));
                Assert.False(string.IsNullOrWhiteSpace(entry.Value));
                Assert.Equal(entry.Value, Loc.Translate(CoopLanguage.Russian, key));
                Assert.Equal(CompositeFormat.Parse(key!).MinimumArgumentCount,
                    CompositeFormat.Parse(entry.Value).MinimumArgumentCount);

                var expected = FormatItems(key!);
                // This previously shipped translation intentionally shows fractional seconds.
                if (key == "Disconnected. Reconnecting in {0}s...")
                    expected = new[] { "0:0.#" };
                Assert.Equal(expected, FormatItems(entry.Value));
            }
        }

        private static string[] FormatItems(string template) =>
            Regex.Matches(template, @"(?<!\{)\{\s*(\d+)(?:\s*,\s*-?\d+)?(?::([^}]*))?\}(?!\})")
                .Select(match => match.Groups[1].Value + ":" + match.Groups[2].Value)
                .OrderBy(item => item, System.StringComparer.Ordinal)
                .ToArray();

        [Fact]
        public void ModLocalizationCalls_HaveRussianCatalogEntries()
        {
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream(Loc.RussianResourceName);
            var keys = XDocument.Load(stream!).Root!.Elements("text")
                .Select(entry => (string?)entry.Attribute("key"))
                .ToHashSet(StringComparer.Ordinal);
            var source = Path.Combine(FindRepositoryRoot(), "src", "SilksongCoop.Mod");
            var errors = new List<string>();
            int calls = 0;

            foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
                .OrderBy(file => file, StringComparer.Ordinal))
            {
                string path = Path.GetRelativePath(source, file);
                if (path.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin")) continue;

                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview));
                foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (invocation.Expression is not MemberAccessExpressionSyntax
                        { Expression: IdentifierNameSyntax { Identifier.ValueText: "Loc" }, Name.Identifier.ValueText: "T" }) continue;

                    calls++;
                    int line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    if (invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression is not LiteralExpressionSyntax literal ||
                        !literal.IsKind(SyntaxKind.StringLiteralExpression))
                        errors.Add($"{path}:{line}: pass the English string literal to Loc.T at the call site");
                    else if (!keys.Contains(literal.Token.ValueText))
                        errors.Add($"{path}:{line}: missing Russian translation for {literal.Token.Text}");
                }
            }

            Assert.True(calls > 0, "No Loc.T calls found in Mod sources.");
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        }

        private static string FindRepositoryRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SilksongCoop.sln"))) return directory.FullName;
            }
            throw new DirectoryNotFoundException($"Could not locate SilksongCoop.sln above {AppContext.BaseDirectory}.");
        }

        [Fact]
        public void InvalidTranslationFormat_UsesFormattedEnglish()
        {
            Assert.Equal("Connected to Partner",
                Loc.FormatWithFallback("Подключение {1}", "Connected to {0}", true, "Partner"));
        }

        [Fact]
        public void SetLanguage_ChangesCurrentTranslation()
        {
            Loc.SetLanguage(CoopLanguage.Russian, systemIsRussian: false);
            Assert.Equal("СТАТУС", Loc.T("STATUS"));

            Loc.SetLanguage(CoopLanguage.English, systemIsRussian: true);
            Assert.Equal("STATUS", Loc.T("STATUS"));
        }

        [Fact]
        public void Translate_RussianUdpRoomLabels_AreTranslated()
        {
            Assert.Equal("СОЗДАТЬ КОМНАТУ UDP", Loc.Translate(CoopLanguage.Russian, "HOST  UDP  (Room Code)"));
            Assert.Equal(
                "Лучше всего работает через Radmin VPN или локальную сеть. Передайте напарнику полный код комнаты.",
                Loc.Translate(CoopLanguage.Russian, "Best with Radmin VPN or LAN. Share the full room code with your partner."));
            Assert.Equal("Код комнаты", Loc.Translate(CoopLanguage.Russian, "Room Code"));
        }
    }
}
