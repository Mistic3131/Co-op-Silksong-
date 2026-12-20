using System;
using SilksongCoop.Core.Interpolation;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    /// <summary>
    /// 4.1.29 (coopfix47): boss sync hardening and the code-review safety fixes.
    /// Boss HP/phase now always follows the host's snapshot (forceHost), the interpolation clock
    /// re-anchors right after a damage hitstop, and the review findings are guarded in source.
    /// </summary>
    public class CoopFix47Tests
    {
        #region Boss snapshot authority

        [Fact]
        public void Host_boss_snapshot_wins_over_a_newer_local_hit()
        {
            var service = new EnemySyncService();
            Assert.True(service.TryAcceptSnapshot(77, 750, dead: false, timestamp: 10));
            service.NoteLocalEnemyState(77, 700, dead: false); // client hit locally: lower hp, newer order

            // without forceHost a higher host snapshot is rejected (local hit not yet on the host)
            Assert.False(service.TryAcceptSnapshot(77, 720, dead: false, timestamp: 20));
            // for a boss sync target the host value is taken as is
            Assert.True(service.TryAcceptSnapshot(77, 720, dead: false, timestamp: 20, forceHost: true));
            Assert.True(service.HasFreshHostAuthority(77));
        }

        [Fact]
        public void ForceHost_snapshot_still_orders_by_timestamp()
        {
            var service = new EnemySyncService();
            Assert.True(service.TryAcceptSnapshot(88, 700, dead: false, timestamp: 50, forceHost: true));
            Assert.False(service.TryAcceptSnapshot(88, 690, dead: false, timestamp: 50, forceHost: true));
            Assert.False(service.TryAcceptSnapshot(88, 690, dead: false, timestamp: 49, forceHost: true));
            Assert.True(service.TryAcceptSnapshot(88, 690, dead: false, timestamp: 51, forceHost: true));
        }

        [Fact]
        public void Host_always_emits_live_boss_targets_and_the_client_forces_them()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.cs");
            Assert.Contains("bool bossTarget = !dead && IsBossSyncTarget(hm);", c);
            Assert.Contains("if (bossTarget)\n                    stateHash = ComputeBossStateHash(hm);", c.Replace("\r\n", "\n"));
            Assert.Contains("if (!bossTarget && !EnemySnapshotSendPolicy.ShouldSend(", c);
            Assert.Contains("bool forceHostBoss = targetAlive && IsBossSyncTarget(target);", c);
            Assert.Contains("allowRespawn: targetAlive, forceHost: forceHostBoss))", c);
        }

        #endregion

        #region Interpolation clock / hitstop

        [Fact]
        public void Hitstop_length_clock_freeze_reanchors_as_soon_as_it_ends()
        {
            var clock = new InterpolationClock();
            Assert.True(clock.TryMap(1000, 1, 2500, true, out _, out _, out _));
            Assert.True(clock.TryMap(1000, 2, 2550, true, out _, out _, out bool frozen));
            Assert.True(frozen);
            Assert.True(clock.TryMap(1000, 3, 2600, true, out _, out _, out frozen));
            Assert.True(frozen);

            // A 100 ms hitstop ends: the mapping is re-anchored (threshold lowered 250 -> 80 ms).
            Assert.True(clock.TryMap(1050, 4, 2650, true, out double mapped, out bool reanchored, out frozen));
            Assert.False(frozen);
            Assert.True(reanchored);
            Assert.Equal(2650.0, mapped);
        }

        [Fact]
        public void Clone_does_not_extrapolate_from_a_frozen_or_stale_snapshot()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/Clones/RemotePlayerController.cs");
            Assert.Contains("public const double FrozenReanchorThresholdMs = 80.0;", ReadRepoFile("src/SilksongCoop.Core/Interpolation/InterpolationClock.cs"));
            Assert.Contains("Time.unscaledTimeAsDouble - _senderClockFrozenSinceUnscaled >= 0.1;", c);
            Assert.Contains("double extrapAgeMs = renderTime - s1.TimestampMs;", c);
            Assert.Contains("float extrapDt = senderClockFrozen || extrapAgeMs > 300.0", c);
        }

        #endregion

        #region Review fixes — source guards

        [Fact]
        public void Watch_return_gets_the_restore_grace_and_invulnerability()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            int start = c.IndexOf("private void ComeBackFromWatch()", StringComparison.Ordinal);
            int end = c.IndexOf("private void RiseForWin()", start, StringComparison.Ordinal);
            Assert.True(start > 0 && end > start);
            string watch = c.Substring(start, end - start);
            Assert.Contains("_restoredAt = Time.unscaledTimeAsDouble;", watch);
            Assert.Contains("EnsureAliveAfterRestore(hero, 0);", watch);

            int rise = c.IndexOf("private void RiseForWin()", StringComparison.Ordinal);
            int riseEnd = c.IndexOf("private static void RefillAndSync(", rise, StringComparison.Ordinal);
            Assert.True(rise > 0 && riseEnd > rise);
            Assert.Contains("EnsureAliveAfterRestore(hero, 0);", c.Substring(rise, riseEnd - rise));
        }

        [Fact]
        public void Rebind_dispose_restores_a_held_hero_and_showhero_checks_parent_slashes()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            int dispose = c.IndexOf("public void Dispose()", StringComparison.Ordinal);
            int disposeEnd = c.IndexOf("private void ResetAllState(", dispose, StringComparison.Ordinal);
            Assert.True(dispose > 0 && disposeEnd > dispose);
            Assert.Contains("RestoreLocalOnSessionEnd();", c.Substring(dispose, disposeEnd - dispose));
            Assert.Contains("if (renderer.GetComponentInParent<NailAttackBase>() != null) continue;", c);
            Assert.Contains("_hiddenHero = null;", c);
            int reset = c.IndexOf("internal static void ResetHooksStatics()", StringComparison.Ordinal);
            int resetEnd = c.IndexOf("}", reset, StringComparison.Ordinal);
            Assert.Contains("_hiddenHero = null;", c.Substring(reset, resetEnd - reset));
        }

        [Fact]
        public void Late_join_cancel_keeps_the_in_flight_jump_recovery()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/LateJoinTeleport.cs");
            int no = c.IndexOf("if (answer == YesNoAnswer.No)", StringComparison.Ordinal);
            int noEnd = c.IndexOf("return true;", no, StringComparison.Ordinal);
            Assert.True(no > 0 && noEnd > no);
            Assert.DoesNotContain("_fadeInPending = false;", c.Substring(no, noEnd - no));
            // the recovery block now runs before the disconnected early return
            int fade = c.IndexOf("if (_fadeInPending)", StringComparison.Ordinal);
            int connected = c.IndexOf("if (session.IsConnected != true || session.IsHost == true)", StringComparison.Ordinal);
            Assert.True(fade > 0 && connected > fade);
            Assert.Contains("_jumpScene/_fadeInPending are NOT reset here", c);
        }

        [Fact]
        public void Review_fixes_stay_in_place()
        {
            string transportSend = ReadRepoFile("src/SilksongCoop.Core/Networking/LiteNetLibTransport.Send.cs");
            Assert.Contains("var item = _reliableQueue.Peek();", transportSend);
            Assert.Contains("_reliableQueue.Dequeue();", transportSend);
            string transportReceive = ReadRepoFile("src/SilksongCoop.Core/Networking/LiteNetLibTransport.Receive.cs");
            Assert.Contains("_rateLimiter.RemovePeer(peer);", transportReceive);
            string redactor = ReadRepoFile("src/SilksongCoop.Core/Diagnostics/LogRedactor.cs");
            Assert.Contains("catch (RegexMatchTimeoutException)", redactor);
            string quest = ReadRepoFile("src/SilksongCoop.Mod/Services/QuestStateSyncManager.cs");
            Assert.Contains("!CanSync || !PlayerData.HasInstance", quest);
            string vitals = ReadRepoFile("src/SilksongCoop.Core/State/VitalsSyncService.cs");
            Assert.Contains("WalletSeedOverflow = false;", vitals.Substring(vitals.IndexOf("if (preserveWallet)", StringComparison.Ordinal), 600));
            string boss = ReadRepoFile("src/SilksongCoop.Mod/State/BossCoopService.cs");
            Assert.Contains("CoopBossFight.Reset();", boss);
            string marker = ReadRepoFile("src/SilksongCoop.Mod/UI/MapPartnerMarker.cs");
            int destroy = marker.IndexOf("private void OnDestroy()", StringComparison.Ordinal);
            Assert.Contains("DestroyAllMarkers();", marker.Substring(destroy, 300));
            string autosave = ReadRepoFile("src/SilksongCoop.Mod/Services/HostAutoSave.cs");
            Assert.Contains("_nextBindEventsAt", autosave);
            string orchestrator = ReadRepoFile("src/SilksongCoop.Mod/Services/NetworkOrchestrator.cs");
            Assert.Contains("_lastRefusedTransformLogAt", orchestrator);
            string revive = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/ReviveLifecycleCoordinator.cs");
            Assert.Contains("if (hero != null && hero.gameObject != null && hero.cState != null)", revive);
        }

        private static string ReadRepoFile(string relativePath)
        {
            var directory = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (System.IO.File.Exists(System.IO.Path.Combine(directory.FullName, "SilksongCoop.sln")))
                {
                    string fullPath = System.IO.Path.Combine(directory.FullName, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    Assert.True(System.IO.File.Exists(fullPath), $"Expected file at {fullPath}");
                    return System.IO.File.ReadAllText(fullPath);
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Could not find repository root.");
        }

        #endregion
    }
}
