using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using TABCoopMod.Core;
using TABCoopMod.Localization;
using TABCoopMod.Sync;
using TABCoopMod.UI;
using Xunit;

namespace TABCoopMod.Tests
{
    public class LocalizationTests
    {
        private static readonly Regex PlaceholderRegex =
            new Regex(@"(?<!\{)\{(\d+)(?:,[^:}]+)?(?::[^}]+)?\}(?!\})", RegexOptions.Compiled);

        [Fact]
        public void AllRegisteredEntries_HaveNonEmptyZhAndEnStrings()
        {
            var entries = Loc.GetAllEntriesForTest();
            Assert.NotNull(entries);
            Assert.True(entries.Count >= 400, $"Expected >= 400 registered localization entries, found {entries.Count}.");

            foreach (var kvp in entries)
            {
                Assert.False(string.IsNullOrWhiteSpace(kvp.Key), "Localization key must not be blank.");
                Assert.False(string.IsNullOrWhiteSpace(kvp.Value.Zh), $"Missing Zh translation for key '{kvp.Key}'.");
                Assert.False(string.IsNullOrWhiteSpace(kvp.Value.En), $"Missing En translation for key '{kvp.Key}'.");
            }
        }

        [Fact]
        public void AllRegisteredEntries_HaveMatchingFormatPlaceholders_AndFormatInBothLanguages()
        {
            var entries = Loc.GetAllEntriesForTest();
            foreach (var kvp in entries)
            {
                string key = kvp.Key;
                string zh = kvp.Value.Zh;
                string en = kvp.Value.En;

                var zhIdx = ExtractPlaceholderIndices(zh);
                var enIdx = ExtractPlaceholderIndices(en);
                Assert.True(
                    zhIdx.SetEquals(enIdx),
                    $"Format placeholder mismatch for key '{key}': Zh={{{string.Join(",", zhIdx.OrderBy(x => x))}}} vs En={{{string.Join(",", enIdx.OrderBy(x => x))}}}.");

                if (zhIdx.Count > 0)
                {
                    int maxIdx = zhIdx.Max();
                    object[] sampleArgs = new object[maxIdx + 1];
                    for (int i = 0; i < sampleArgs.Length; i++)
                        sampleArgs[i] = 42; // int satisfies default, D, D2, F1, etc. under InvariantCulture

                    using (Loc.BeginLanguageScopeForTest(true))
                    {
                        string expectedZh = string.Format(CultureInfo.InvariantCulture, zh, sampleArgs);
                        string actualZh = Loc.F(key, sampleArgs);
                        Assert.Equal(expectedZh, actualZh);
                    }

                    using (Loc.BeginLanguageScopeForTest(false))
                    {
                        string expectedEn = string.Format(CultureInfo.InvariantCulture, en, sampleArgs);
                        string actualEn = Loc.F(key, sampleArgs);
                        Assert.Equal(expectedEn, actualEn);
                    }
                }
            }
        }

        [Fact]
        public void WireEncoding_RoundTripsAcrossPeerLanguages()
        {
            string rejectWire = Loc.Wire("reject.host_loading");
            Assert.True(Loc.IsWireKey(rejectWire, "reject.host_loading"));
            Assert.False(Loc.IsWireKey(rejectWire, "reject.host_syncing"));
            Assert.False(Loc.IsWireKey("plain text", "reject.host_loading"));

            using (Loc.BeginLanguageScopeForTest(true))
            {
                Assert.Equal(Loc.T("reject.host_loading"), Loc.FromWire(rejectWire));
                string dc = Loc.FromWire(Loc.WireF("sync.peer_dc_host_mf", "Alice", 2));
                Assert.Contains("Alice", dc);
                Assert.Contains("P2", dc);
            }

            using (Loc.BeginLanguageScopeForTest(false))
            {
                Assert.Equal(Loc.T("reject.host_loading"), Loc.FromWire(rejectWire));
                string dc = Loc.FromWire(Loc.WireF("sync.peer_dc_host_mf", "Alice", 2));
                Assert.Contains("Alice", dc);
                Assert.Contains("P2", dc);
                Assert.Contains("disconnected", dc, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Equal("legacy plain reason", Loc.FromWire("legacy plain reason"));
            Assert.Equal("unknown.loc.key", Loc.T("unknown.loc.key"));
        }

        [Fact]
        public void BeginLanguageScopeForTest_SwitchesPickAndDirectLookupCleanly()
        {
            bool initial = Loc.IsChinese;
            using (Loc.BeginLanguageScopeForTest(true))
            {
                Assert.True(Loc.IsChinese);
                Assert.Equal("中文", Loc.Pick("中文", "English"));
                Assert.Equal("多人合作模式", Loc.T("menu.coop_button"));

                using (Loc.BeginLanguageScopeForTest(false))
                {
                    Assert.False(Loc.IsChinese);
                    Assert.Equal("English", Loc.Pick("中文", "English"));
                    Assert.Equal("CO-OP MULTIPLAYER", Loc.T("menu.coop_button"));
                }

                Assert.True(Loc.IsChinese);
            }
            Assert.Equal(initial, Loc.IsChinese);
        }

        [Fact]
        public void CoopTechAndWorkshopDisplayStrings_SupportBothLanguages()
        {
            foreach (var spec in CoopTechManager.AllSpecs)
            {
                Assert.False(string.IsNullOrWhiteSpace(spec.TitleZh));
                Assert.False(string.IsNullOrWhiteSpace(spec.TitleEn));
                Assert.False(string.IsNullOrWhiteSpace(spec.DescZh));
                Assert.False(string.IsNullOrWhiteSpace(spec.DescEn));
                Assert.False(string.IsNullOrWhiteSpace(spec.CompleteZh));
                Assert.False(string.IsNullOrWhiteSpace(spec.CompleteEn));

                using (Loc.BeginLanguageScopeForTest(true))
                {
                    Assert.Equal(spec.TitleZh, CoopTechManager.GetLocalizedTitle(spec));
                    Assert.Equal(spec.DescZh, CoopTechManager.GetLocalizedDescription(spec));
                    Assert.Equal(spec.CompleteZh, CoopTechManager.GetLocalizedCompleteText(spec));
                }

                using (Loc.BeginLanguageScopeForTest(false))
                {
                    Assert.Equal(spec.TitleEn, CoopTechManager.GetLocalizedTitle(spec));
                    Assert.Equal(spec.DescEn, CoopTechManager.GetLocalizedDescription(spec));
                    Assert.Equal(spec.CompleteEn, CoopTechManager.GetLocalizedCompleteText(spec));
                }
            }

            using (Loc.BeginLanguageScopeForTest(true))
            {
                Assert.Equal("木材工坊", WonderCrowdfundManager.GetRequiredWorkshopDisplayName(FunctionalWonderType.Telescope));
                Assert.Equal("石材工坊", WonderCrowdfundManager.GetRequiredWorkshopDisplayName(FunctionalWonderType.Academy));
                Assert.Equal("铸造厂", WonderCrowdfundManager.GetRequiredWorkshopDisplayName(FunctionalWonderType.Spire));
            }

            using (Loc.BeginLanguageScopeForTest(false))
            {
                Assert.Equal("Wood Workshop", WonderCrowdfundManager.GetRequiredWorkshopDisplayName(FunctionalWonderType.Telescope));
                Assert.Equal("Stone Workshop", WonderCrowdfundManager.GetRequiredWorkshopDisplayName(FunctionalWonderType.Academy));
                Assert.Equal("Foundry", WonderCrowdfundManager.GetRequiredWorkshopDisplayName(FunctionalWonderType.Spire));
            }

            Assert.False(string.IsNullOrWhiteSpace(NativeUiToolkit.ResolveUiFontFamily()));
            using (Loc.BeginLanguageScopeForTest(false))
                Assert.Contains("Vanilla", ModLoaderCompat.FormatVersionTagDisplay("0.3.7"), StringComparison.OrdinalIgnoreCase);
            using (Loc.BeginLanguageScopeForTest(true))
                Assert.Contains("原版", ModLoaderCompat.FormatVersionTagDisplay("0.3.7"), StringComparison.OrdinalIgnoreCase);
        }

        private static HashSet<int> ExtractPlaceholderIndices(string template)
        {
            var indices = new HashSet<int>();
            if (string.IsNullOrEmpty(template)) return indices;
            foreach (Match m in PlaceholderRegex.Matches(template))
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                    indices.Add(idx);
            }
            return indices;
        }
    }
}
