using System;
using System.IO;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Regression guards for the code-review fixes in 4.1.23 (coopfix41): silk gain clamp,
    /// shop numeric/enum reads and item-name consistency, and the Bonetown story-skip guard.
    /// </summary>
    public class CodeReviewFixTests
    {
        [Fact]
        public void LocalSilkGained_KeepsSilkUnits_AndClampsNegativeToZero()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 2, 0, 0, 0);

            service.OnLocalSilkGained(9, 18);
            Assert.Equal(18, service.LocalSilk);

            service.OnLocalSilkGained(1, 9);
            Assert.Equal(9, service.LocalSilk);

            service.OnLocalSilkGained(1, -3);
            Assert.Equal(0, service.LocalSilk);
        }

        [Fact]
        public void ShopHooks_ReadsNumericFlagsSafely_AndOnlyNamesSupportedItems()
        {
            string shop = ReadRepoFile("src/SilksongCoop.Mod/Hooks/ShopHooks.cs");
            // PlayerData.GetInt unboxes enums directly (InvalidCastException), so the hook uses
            // the explicit converter for both sub-item and extra-int flags.
            Assert.Contains("TryReadPlayerInt(playerData, intName!, out int intValue)", shop);
            Assert.Contains("TryReadPlayerInt(playerData, opName!, out int opValue)", shop);
            Assert.DoesNotContain("playerData.GetInt(intName!)", shop);
            Assert.DoesNotContain("playerData.GetInt(opName!)", shop);
            Assert.Contains("raw.GetType().IsEnum", shop);
            Assert.Contains("Convert.ToInt32(raw)", shop);
            Assert.Contains("if (intValue == -9999) return false;", shop);
            Assert.Contains("if (got == -9999) return false;", shop);
            // ItemName is only set together with a supported ItemKind (validator rejects None + name).
            Assert.Contains("itemKind = (byte)ShopPurchaseItemKind.Tool;\n                        itemName = savedItem.name;", Normalize(shop));
            Assert.Contains("itemKind = (byte)ShopPurchaseItemKind.Collectable;\n                        itemName = savedItem.name;", Normalize(shop));
            int branch = shop.IndexOf("itemKind = (byte)ShopPurchaseItemKind.Collectable;", StringComparison.Ordinal);
            int after = shop.IndexOf("// 6. Upgrade-from item", branch, StringComparison.Ordinal);
            Assert.True(branch > 0 && after > branch);
            Assert.DoesNotContain("itemName = savedItem.name;", shop.Substring(after));
        }

        [Fact]
        public void StorySkip_RunningBonetownCutscene_StopsWeaknessSkip_AndNoDuplicateCancel()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/Hooks/StorySkipHooks.cs");
            Assert.Contains("private static bool TrySkipBonetownStory(Scene scene)", file);
            Assert.Contains("if (!TrySkipBonetownStory(scene)) return;", file);
            Assert.Contains("if (string.Equals(boolName, BonetownIntroFlag, StringComparison.Ordinal)) return;", file);
            int fsmsBlock = file.IndexOf("private static bool TrySkipBonetownStory", StringComparison.Ordinal);
            int log = file.IndexOf("leaving the running cutscene to finish natively", fsmsBlock, StringComparison.Ordinal);
            int ret = file.IndexOf("return false;", log, StringComparison.Ordinal);
            Assert.True(log > fsmsBlock && ret > log, "the running-cutscene branch must return false");
            int cancel = file.IndexOf("CancelWeaknessForFlag(scene, BonetownIntroFlag, fsms);", ret, StringComparison.Ordinal);
            int ok = file.IndexOf("return true;", cancel, StringComparison.Ordinal);
            Assert.True(cancel > ret && ok > cancel, "the completed skip path must return true");
        }

        [Fact]
        public void SessionReset_ClearsUnfinishedRescue_AndBossFightState()
        {
            string rebind = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            int reset = rebind.IndexOf("public void OnSessionReset()", StringComparison.Ordinal);
            Assert.True(reset > 0);
            string block = rebind.Substring(reset, Math.Min(700, rebind.Length - reset));
            Assert.Contains("_rescuing = null;", block);
            Assert.Contains("_heal = 0;", block);
            Assert.Contains("_bindDone = false;", block);
            int bodyEnd = block.IndexOf("}", StringComparison.Ordinal);
            Assert.True(bodyEnd > block.IndexOf("_bindDone = false;", StringComparison.Ordinal),
                "rescue state must be cleared inside OnSessionReset itself");

            string boss = Normalize(ReadRepoFile("src/SilksongCoop.Mod/State/BossCoopService.cs"));
            Assert.Contains("if (_holding || _hostGateActive || !string.IsNullOrEmpty(_activeFightKey) || _hasSyncedPercent ||", boss);
            Assert.Contains("Peers.Count > 0 || ScaledHp.Count > 0 || CoopBossFight.IsFightActive)", boss);
            Assert.Contains("ResetAll();", boss);
        }

        private static string Normalize(string text) => text.Replace("\r\n", "\n");

        private static string ReadRepoFile(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SilksongCoop.sln")))
                {
                    string fullPath = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
                    Assert.True(File.Exists(fullPath), $"Expected file at {fullPath}");
                    return File.ReadAllText(fullPath);
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Could not find repository root.");
        }
    }
}
