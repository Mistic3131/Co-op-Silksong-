using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    /// <summary>
    /// 4.1.28 live-test fixes: a fresh down right after a freed down is a real new cocoon (only
    /// a retry of the old down is dropped), a freed hero keeps the revive's invulnerability
    /// window, the hero's look is restored without waking the sleeping nail-slash meshes, the
    /// friend's cocoon is shown again after its object was unloaded, and the late-join "yes"
    /// keeps its time while the guest is in no state to move.
    /// </summary>
    public class RebindBossReviveTests
    {
        #region Rules

        [Fact]
        public void Fresh_down_right_after_a_freed_is_never_dropped()
        {
            // a fresh down (the freed player fell again at once) is accepted even inside the grace
            Assert.False(RebindRule.IgnoreDownAfterFreed(true, 100.5, 100.0, 1.5f));
            Assert.False(RebindRule.IgnoreDownAfterFreed(true, 100.0, 100.0, 1.5f));
            // a retry of the old down right after the Freed is the stale duplicate to drop
            Assert.True(RebindRule.IgnoreDownAfterFreed(false, 100.5, 100.0, 1.5f));
            Assert.True(RebindRule.IgnoreDownAfterFreed(false, 100.0, 100.0, 1.5f));
            // outside the grace nothing is dropped, and no freed time means no grace at all
            Assert.False(RebindRule.IgnoreDownAfterFreed(false, 102.0, 100.0, 1.5f));
            Assert.False(RebindRule.IgnoreDownAfterFreed(false, 100.5, -1.0, 1.5f));
            Assert.False(RebindRule.IgnoreDownAfterFreed(false, 100.5, 100.0, 0f));
        }

        [Fact]
        public void Restore_invulnerability_takes_the_longer_of_game_and_revive()
        {
            // the revive window (2.5 s by default) wins over the game's short hit window
            Assert.Equal(2.5f, RebindRule.RestoreInvulnerability(1.0f, 2.5f));
            // a game window longer than the configured one is kept
            Assert.Equal(3.0f, RebindRule.RestoreInvulnerability(3.0f, 2.5f));
            // no revive setting configured: the game's own window stays
            Assert.Equal(1.0f, RebindRule.RestoreInvulnerability(1.0f, 0f));
            // never negative, capped at 10 s
            Assert.Equal(0f, RebindRule.RestoreInvulnerability(-1f, -1f));
            Assert.Equal(10f, RebindRule.RestoreInvulnerability(1f, 50f));
            Assert.Equal(10f, RebindRule.RestoreInvulnerability(50f, 0f));
        }

        #endregion

        #region Packet

        [Fact]
        public void Down_fresh_flag_survives_the_wire_and_stays_valid()
        {
            var original = new RebindCocoonPacket
            {
                Header = new PacketHeader(PacketType.RebindCocoon, NetworkChannels.World, 9, 4242),
                Kind = (byte)RebindCocoonKind.Down,
                PlayerId = 0x0102030405060708UL,
                X = 5f,
                Y = -2f,
                WindowSeconds = 0f,
                SceneHash = 12345,
                Flags = RebindCocoonFlags.DownFresh
            };

            Span<byte> buffer = stackalloc byte[RebindCocoonPacket.WireSize + 8];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            Assert.Equal(RebindCocoonPacket.WireSize, writer.Position);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = RebindCocoonPacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal(RebindCocoonKind.Down, roundtrip.GetKind());
            Assert.Equal(RebindCocoonFlags.DownFresh, roundtrip.Flags);
            Assert.True(RebindCocoonPacket.IsValid(in roundtrip));

            // a retry (no flag) stays a retry and is still a valid packet
            var retry = original;
            retry.Flags = 0;
            Assert.True(RebindCocoonPacket.IsValid(in retry));
            Assert.NotEqual(0, RebindCocoonFlags.DownFresh);
        }

        #endregion

        #region Source guards

        [Fact]
        public void ShowHero_restores_only_the_renderers_it_hid_and_never_a_slash()
        {
            // Regression guard (4.1.28): ShowHero used to enable every child renderer on the way
            // back, waking the nail-slash meshes the game keeps off while idle — a frozen white
            // slash stuck to the hero after every revive, wherever it happened.
            string c = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            int start = c.IndexOf("private static void ShowHero(HeroController hero, bool shown)", StringComparison.Ordinal);
            Assert.True(start > 0);
            int end = c.IndexOf("private void EndDown(bool backToCocoon)", start, StringComparison.Ordinal);
            Assert.True(end > start);
            string show = c.Substring(start, end - start);

            Assert.DoesNotContain("renderer.enabled = shown", show);
            Assert.Contains("_hiddenRenderers.Add(renderer);", show);
            Assert.Contains("renderer.enabled = false;", show);
            Assert.Contains("if (renderer.GetComponentInParent<NailAttackBase>() != null) continue;", show);
            Assert.Contains("renderer.enabled = true;", show);
            Assert.Contains("var body = hero.GetComponent<MeshRenderer>();", show);
            // the hero's own body is what comes back when nothing was recorded (fresh hero)
            Assert.Contains("if (body != null) body.enabled = true;", show);
        }

        [Fact]
        public void Host_takes_a_fresh_down_after_a_freed_and_only_drops_a_retry()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            Assert.Contains("bool fresh = (packet.Flags & RebindCocoonFlags.DownFresh) != 0;", c);
            Assert.Contains("RebindRule.IgnoreDownAfterFreed(fresh, Time.unscaledTimeAsDouble,", c);
            Assert.Contains("RegisterRemoteDown(senderId, packet.X, packet.Y, packet.SceneHash, windowSeconds, packet.PassedSeconds, fresh);", c);
            Assert.Contains("Flags = fresh ? RebindCocoonFlags.DownFresh : (byte)0", c);
            // the first Down of a down is fresh, its one-second retries are not
            Assert.Contains("SendRaw(BuildDownRequest(localId, sceneHash, fresh: true));", c);
            Assert.Contains("SendRaw(BuildDownRequest(LocalId(), LocalSceneHash(), fresh: false));", c);
            // a client's Down news from the host keeps the fresh flag; its cocoon register uses it
            Assert.Contains("Flags = item.Kind == RebindCocoonKind.Down ? RebindCocoonFlags.DownFresh : (byte)0", c);
            Assert.Contains("(packet.Flags & RebindCocoonFlags.DownFresh) != 0);", c);
            Assert.Contains("if (RebindRule.IgnoreDownAfterFreed(fresh, Time.unscaledTimeAsDouble,", c);
        }

        [Fact]
        public void Freed_hero_gets_the_configured_revive_invulnerability_window()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            Assert.Contains("float duration = RebindRule.RestoreInvulnerability(hero.INVUL_TIME, reviveInvul);", c);
            Assert.Contains("SilksongCoopPlugin.Instance?.ReviveInvulnerabilityConfig?.Value", c);
            Assert.Contains("_invulnWatchdogUntil = Time.unscaledTime + Math.Max(1f, duration) + 3f;", c);
        }

        [Fact]
        public void A_remote_cocoon_whose_object_was_unloaded_is_shown_again()
        {
            // Regression guard (4.1.28): a room reload destroyed the look's object while the
            // coordinator still had Visible=true, so the friend's cocoon never came back.
            string c = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            Assert.Contains("bool lost = cocoon.Visible && !RebindLook.IsShowing(id);", c);
            Assert.Contains("if (show && (!cocoon.Visible || lost))", c);
            Assert.Contains("now - cocoon.LastShowTry >= 0.5", c);
            string look = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindLook.cs");
            Assert.Contains("public static bool IsShowing(ulong player) =>", look);
            Assert.Contains("Looks.TryGetValue(player, out var look) && look.Cocoon != null;", look);
        }

        [Fact]
        public void Late_join_yes_keeps_its_time_while_the_guest_cannot_move()
        {
            // Regression guard (4.1.28): the 3-minute give-up ran even while the guest was dead,
            // downed, watching or in a cutscene/transition, cancelling a move they had accepted.
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/LateJoinTeleport.cs");
            Assert.Contains("private static void PauseGiveUpWhileBlocked()", c);
            Assert.Contains("if (_stage == Stage.Armed) _armedAt = Time.unscaledTime;", c);
            int guards = 0;
            int at = 0;
            while ((at = c.IndexOf("PauseGiveUpWhileBlocked();", at, StringComparison.Ordinal)) >= 0)
            {
                guards++;
                at += 10;
            }
            // the blocked-state guards of Pump (dead/downed/spectating, hero dead or in a
            // transition, cutscene, no input) all pause the clock
            Assert.True(guards >= 4, $"expected the blocked-state guards to pause the clock, saw {guards} calls");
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
