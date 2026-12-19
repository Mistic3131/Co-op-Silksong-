using System;
using System.IO;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Regression guards for the live-test fixes of 4.1.25 (coopfix43):
    /// - the empty-gate room jump finishes the hero's own scene entry (no stuck EXITING_SCENE,
    ///   no NO_DAMAGE/invulnerability, silk audio resumed);
    /// - revive-at-partner / bench respawn restore FULL_DAMAGE, clean the leftover death burst
    ///   (HeroDeathSequence) and have invulnerability watchdogs;
    /// - the wallet cocoon replica is stripped like RebindLook.CopyCocoon and placed at the
    ///   marker transform (matching HeroCorpseMarkerFollow) instead of marker.Position.
    /// </summary>
    public class LiveTestFixTests
    {
        [Fact]
        public void JumpRoom_CompletesHeroEntryAfterEmptyGateTransition()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/State/LateJoinTeleport.cs");
            Assert.Contains("CompleteHeroEntryAfterJump();", file);
            int complete = file.IndexOf("CompleteHeroEntryAfterJump();", StringComparison.Ordinal);
            int fade = file.IndexOf("fadeGm.FadeSceneIn();", complete, StringComparison.Ordinal);
            Assert.True(fade > complete, "hero entry must be completed before the fade-in");
            Assert.Contains("AccessTools.Method(typeof(HeroController), \"SendHeroInPosition\", new[] { typeof(bool) })", file);
            Assert.Contains("AccessTools.Method(typeof(HeroController), \"FinishedEnteringScene\", new[] { typeof(bool), typeof(bool) })", file);
            Assert.Contains("SilkSpool.ResumeSilkAudio();", file);
            Assert.Contains("if (hero.cState.isPaused) hero.UnPause();", file);
            Assert.Contains("completed hero entry after the room jump", file);
        }

        [Fact]
        public void ReviveAtPartner_RestoresFullDamage_AndCleansDeathEffects()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/ReviveLifecycleCoordinator.cs");
            Assert.Contains("DestroyLeftoverDeathEffects();", file);
            Assert.Contains("internal static void DestroyLeftoverDeathEffects()", file);
            Assert.Contains("FindObjectsByType<HeroDeathSequence>(", file);
            Assert.Contains("UnityEngine.Object.Destroy(effect.gameObject);", file);
            // Revive-at-partner: spectator NO_DAMAGE must be reverted before Respawn (Respawn
            // clears playerData.isInvincible but not the hero's damageMode field).
            int tryRevive = file.IndexOf("public bool TryReviveAtPartner(", StringComparison.Ordinal);
            int damage = file.IndexOf("try { hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE); } catch { }", tryRevive, StringComparison.Ordinal);
            int runRespawn = file.IndexOf("private IEnumerator RunReviveRespawn(", tryRevive, StringComparison.Ordinal);
            Assert.True(tryRevive > 0 && damage > tryRevive && (runRespawn < 0 || damage < runRespawn));
            // The timed invulnerability routine always restores the damage mode in finally
            // and has a watchdog for a lost routine.
            int routine = file.IndexOf("private IEnumerator ReviveInvulnerabilityRoutine(", StringComparison.Ordinal);
            int finallyBlock = file.IndexOf("finally", routine, StringComparison.Ordinal);
            string tail = file.Substring(finallyBlock, Math.Min(1400, file.Length - finallyBlock));
            Assert.Contains("hero.cState.invulnerable = false;", tail);
            Assert.Contains("hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE);", tail);
            Assert.Contains("TickReviveInvulnerabilityWatchdog();", file);
            Assert.Contains("cleared a stuck revive invulnerability window", file);
            Assert.Contains("if (hero.cState != null && hero.cState.isPaused) hero.UnPause();", file);
        }

        [Fact]
        public void Rebind_Restore_HasInvulnerabilityWatchdog_AndCleansDeathEffects()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            Assert.Contains("TickInvulnerabilityWatchdog();", file);
            Assert.Contains("private static void TickInvulnerabilityWatchdog()", file);
            Assert.Contains("AccessTools.Field(typeof(HeroController), \"hazardInvulnRoutine\")", file);
            Assert.Contains("cleared a stuck invulnerability window after restore", file);
            Assert.Contains("ReviveLifecycleCoordinator.DestroyLeftoverDeathEffects();", file);
            Assert.Contains("if (hero.cState != null && hero.cState.isPaused) hero.UnPause();", file);
            int restore = file.IndexOf("private void Restore(byte heal = 0)", StringComparison.Ordinal);
            int clean = file.IndexOf("ReviveLifecycleCoordinator.DestroyLeftoverDeathEffects();", restore, StringComparison.Ordinal);
            Assert.True(restore > 0 && clean > restore);
        }

        [Fact]
        public void WalletCocoon_Replica_UsesMarkerTransform_AndStripsGameplayComponents()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/WalletCocoonController.cs");
            Assert.Contains("private static bool IsKeptVisualComponent(Component c)", c);
            Assert.Contains("tk2dBaseSprite", c);
            Assert.Contains("UnityEngine.Object.DestroyImmediate(component);", c);
            Assert.Contains("private static HeroCorpseMarker? ResolveMarker(WalletCocoonEntry entry)", c);
            Assert.Contains("marker.transform.position", c);
            Assert.Contains("t.rotation = marker.transform.rotation;", c);
            Assert.DoesNotContain("return marker.Position;", c);
        }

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
