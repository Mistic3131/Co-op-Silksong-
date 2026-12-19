using System;
using System.Linq;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    /// <summary>
    /// Pure coverage for the Rebind rescue feature ("save a downed friend"): its rules and
    /// per-visit rescue limits, the cocoon window state, the host-side room ordering and the
    /// wire packet. The game-facing coordinator is not referenced here (the test project
    /// references Core only).
    /// </summary>
    public class RebindCocoonTests
    {
        private static NetworkPeerId Peer(ulong value) => new NetworkPeerId(value, $"Peer{value}");

        #region Rules

        [Fact]
        public void A_death_with_a_friend_up_goes_down() =>
            Assert.True(RebindRule.MayGoDown(true, false, true, 0, 1));

        [Fact]
        public void No_down_when_off_non_lethal_alone_or_used_up()
        {
            Assert.False(RebindRule.MayGoDown(false, false, true, 0, 1));
            Assert.False(RebindRule.MayGoDown(true, true, true, 0, 1));
            Assert.False(RebindRule.MayGoDown(true, false, false, 0, 1));
            Assert.False(RebindRule.MayGoDown(true, false, true, 1, 1));
        }

        [Fact]
        public void Two_rescues_per_fight_allow_a_second_down() =>
            Assert.True(RebindRule.MayGoDown(true, false, true, 1, 2));

        [Fact]
        public void Zero_rescues_per_fight_disables_the_down() =>
            Assert.False(RebindRule.MayGoDown(true, false, true, 0, 0));

        [Fact]
        public void Only_a_hazard_hit_in_the_deaths_own_frame_puts_the_down_on_safe_ground()
        {
            Assert.True(RebindRule.OnSafeGround(true, 100, 100));
            Assert.False(RebindRule.OnSafeGround(true, 40, 100));
            Assert.False(RebindRule.OnSafeGround(false, 100, 100));
        }

        [Fact]
        public void At_the_cocoon_within_two_and_a_half_units()
        {
            Assert.True(RebindRule.AtCocoon(0f, 0f));
            Assert.True(RebindRule.AtCocoon(1.7f, 1.7f));
            Assert.True(RebindRule.AtCocoon(2.4f, 0f));
            Assert.False(RebindRule.AtCocoon(1.8f, 1.8f));
            Assert.False(RebindRule.AtCocoon(2.5f, 0.01f));
        }

        [Fact]
        public void Letting_go_needs_a_held_jump()
        {
            Assert.False(RebindRule.LetGo(0f));
            Assert.False(RebindRule.LetGo(1.49f));
            Assert.True(RebindRule.LetGo(1.5f));
        }

        [Fact]
        public void A_window_of_zero_never_expires()
        {
            Assert.False(RebindRule.WindowOver(0f, 100000.0));
            Assert.False(RebindRule.WindowOver(10f, 9.99));
            Assert.True(RebindRule.WindowOver(10f, 10.0));
        }

        [Fact]
        public void A_freed_down_always_gets_at_least_one_heal_and_unfreed_none()
        {
            Assert.Equal((byte)0, RebindRule.HealFor(false, 5));
            Assert.Equal((byte)1, RebindRule.HealFor(true, 0));
            Assert.Equal((byte)3, RebindRule.HealFor(true, 3));
            Assert.Equal((byte)255, RebindRule.HealFor(true, 400));
        }

        [Fact]
        public void Restore_always_leaves_at_least_one_mask_and_adds_the_bind_heal()
        {
            // the common case: freed at 0 health with the Bind's heal of 3
            Assert.Equal(3, RebindRule.RestoreHealth(0, 3));
            // a rise / Ended with no heal must still not leave the hero at zero health
            Assert.Equal(1, RebindRule.RestoreHealth(0, 0));
            Assert.Equal(1, RebindRule.RestoreHealth(-4, 0));
            // a heal on top of remaining health is added as is
            Assert.Equal(2, RebindRule.RestoreHealth(1, 2));
            // already alive and no heal: nothing to add
            Assert.Equal(0, RebindRule.RestoreHealth(3, 0));
            Assert.Equal(0, RebindRule.RestoreHealth(1, 0, minMasks: 1));
            // a larger minimum is honoured
            Assert.Equal(4, RebindRule.RestoreHealth(1, 0, minMasks: 5));
        }

        [Fact]
        public void Restore_grace_covers_only_the_moment_right_after_a_freed_down()
        {
            Assert.False(RebindRule.InRestoreGrace(100.0, -1.0, 1.5f));
            Assert.False(RebindRule.InRestoreGrace(99.0, 100.0, 1.5f));
            Assert.True(RebindRule.InRestoreGrace(100.0, 100.0, 1.5f));
            Assert.True(RebindRule.InRestoreGrace(101.4, 100.0, 1.5f));
            Assert.False(RebindRule.InRestoreGrace(101.5, 100.0, 1.5f));
            Assert.False(RebindRule.InRestoreGrace(100.5, 100.0, 0f));
        }

        #endregion

        #region Usage / limits

        [Fact]
        public void Usage_resets_on_a_new_room_at_a_bench_and_when_a_fight_starts()
        {
            var usage = new RebindUsage();
            usage.ObserveRoom("Room_A", atBench: false);
            Assert.True(usage.MayGoDown(1));
            usage.RecordRescue();
            Assert.Equal(1, usage.Used);
            Assert.False(usage.MayGoDown(1));

            usage.ObserveRoom("Room_A", atBench: false);
            Assert.Equal(1, usage.Used);

            usage.ObserveRoom("Room_B", atBench: false);
            Assert.Equal(0, usage.Used);

            usage.RecordRescue();
            usage.ObserveRoom("Room_B", atBench: true);
            Assert.Equal(0, usage.Used);

            usage.RecordRescue();
            usage.ResetForFight();
            Assert.Equal(0, usage.Used);
        }

        [Fact]
        public void Usage_allows_second_rescue_with_two_per_fight()
        {
            var usage = new RebindUsage();
            usage.ObserveRoom("Arena", false);
            usage.RecordRescue();
            Assert.True(usage.MayGoDown(2));
            usage.RecordRescue();
            Assert.False(usage.MayGoDown(2));
        }

        #endregion

        #region Cocoon window state

        [Fact]
        public void Window_counts_elapsed_seconds_and_expires_when_the_time_is_over()
        {
            var window = new RebindWindow();
            window.Start("Room_A", now: 100.0, windowSeconds: 10f);
            Assert.True(window.Active);
            Assert.False(window.Accepted);
            Assert.Equal(0.0, window.Elapsed(100.0));
            Assert.False(window.IsWindowOver(109.9));
            Assert.True(window.IsWindowOver(110.0));
            Assert.Equal((ushort)7, window.PassedSeconds(107.6));

            window.Accept(20f);
            Assert.True(window.Accepted);
            Assert.Equal(20f, window.WindowSeconds);
            Assert.False(window.IsWindowOver(115.0));
        }

        [Fact]
        public void A_window_of_zero_has_no_limit()
        {
            var window = new RebindWindow();
            window.Start("Room_A", 0.0, 0f);
            Assert.False(window.IsWindowOver(1e9));
        }

        [Fact]
        public void A_pending_bind_defers_the_end_and_a_failed_bind_ends_it_if_expired()
        {
            var window = new RebindWindow();
            window.Start("R", 0.0, 5f);
            window.BindBegun(2);

            // window ran out while the Bind is under way: the down waits for the Bind
            Assert.False(window.RequestEnd());
            Assert.True(window.ExpiredPending);
            Assert.True(window.Active);

            // the Bind failed: the down ends now
            Assert.True(window.BindFailed(2));
            Assert.Null(window.PendingRescuer);
        }

        [Fact]
        public void A_failed_bind_before_expiry_keeps_the_window_open()
        {
            var window = new RebindWindow();
            window.Start("R", 0.0, 5f);
            window.BindBegun(2);
            Assert.False(window.BindFailed(2));
            Assert.False(window.ExpiredPending);
            Assert.True(window.Active);

            // no rescuer pending any more: expiry ends the down at once
            Assert.True(window.RequestEnd());
        }

        [Fact]
        public void A_stranger_failing_does_not_clear_another_rescuers_pending_bind()
        {
            var window = new RebindWindow();
            window.Start("R", 0.0, 5f);
            window.BindBegun(2);
            Assert.False(window.BindFailed(3));
            Assert.Equal(2UL, window.PendingRescuer);
        }

        [Fact]
        public void Stopping_clears_everything()
        {
            var window = new RebindWindow();
            window.Start("R", 0.0, 5f);
            window.BindBegun(2);
            window.RequestEnd();
            window.Stop();
            Assert.False(window.Active);
            Assert.False(window.Accepted);
            Assert.False(window.ExpiredPending);
            Assert.Null(window.PendingRescuer);
        }

        #endregion

        #region Host room ordering

        private static readonly ulong[] None = Array.Empty<ulong>();

        private static RebindRooms Downed(ulong id = 1, params ulong[] up)
        {
            var rooms = new RebindRooms();
            rooms.Down(id, "R", up.Length == 0 ? new ulong[] { 2 } : up);
            return rooms;
        }

        [Fact]
        public void Down_with_a_friend_up_is_news_for_the_room()
        {
            var news = new RebindRooms().Down(1, "R", new ulong[] { 2 });
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Down, 1, "R", 0) }, news);
        }

        [Fact]
        public void Down_news_carries_the_cocoon_position_so_peers_draw_it_where_the_player_fell()
        {
            var rooms = new RebindRooms();
            var news = Assert.Single(rooms.Down(1, "R", new ulong[] { 2 }, 12.5f, -3.25f));
            Assert.Equal(RebindCocoonKind.Down, news.Kind);
            Assert.Equal(12.5f, news.X);
            Assert.Equal(-3.25f, news.Y);

            // a late viewer hears the same position
            var late = Assert.Single(rooms.DownsFor("R"));
            Assert.Equal(12.5f, late.X);
            Assert.Equal(-3.25f, late.Y);

            // a resent Down updates the position without restarting the down
            var again = Assert.Single(rooms.Down(1, "R", new ulong[] { 2 }, 20f, 5f));
            Assert.Equal(20f, again.X);
            Assert.Equal(5f, again.Y);
            Assert.Single(rooms.DownedIn("R"));
        }

        [Fact]
        public void Down_with_no_one_up_ends_at_once()
        {
            var rooms = new RebindRooms();
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Ended, 1, "R", 0) }, rooms.Down(1, "R", None));
            Assert.Empty(rooms.DownedIn("R"));
        }

        [Fact]
        public void Last_up_going_down_ends_every_window()
        {
            var rooms = Downed();
            var news = rooms.Down(2, "R", None);
            Assert.Equal(new ulong[] { 1, 2 }, news.Where(n => n.Kind == RebindCocoonKind.Ended).Select(n => n.Player).OrderBy(p => p));
            Assert.Empty(rooms.DownedIn("R"));
        }

        [Fact]
        public void A_duplicated_down_keeps_the_window_and_the_pending_rescuer()
        {
            double now = 50.0;
            var rooms = new RebindRooms(() => now);
            rooms.Down(1, "R", new ulong[] { 2 });
            rooms.Begun(2, 1);
            now = 60.0;
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Down, 1, "R", 0) }, rooms.Down(1, "R", new ulong[] { 2 }));
            Assert.Equal(10, Assert.Single(rooms.DownsFor("R")).Passed);
            Assert.Empty(rooms.Expired(1));
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Freed, 1, "R", 1) }, rooms.Done(2, 1, 1));
        }

        [Fact]
        public void A_down_in_another_room_replaces_the_old_one()
        {
            var rooms = new RebindRooms();
            rooms.Down(1, "R", new ulong[] { 2 });
            var news = rooms.Down(1, "Other", new ulong[] { 2 });
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Down, 1, "Other", 0) }, news);
            Assert.Empty(rooms.DownedIn("R"));
            Assert.Equal(new ulong[] { 1 }, rooms.DownedIn("Other"));
        }

        [Fact]
        public void Done_frees_with_the_heal()
        {
            var rooms = Downed();
            Assert.Empty(rooms.Begun(2, 1));
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Freed, 1, "R", 3) }, rooms.Done(2, 1, 3));
            Assert.Empty(rooms.DownedIn("R"));
        }

        [Fact]
        public void Expired_ends_without_a_pending_rescue()
        {
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Ended, 1, "R", 0) }, Downed().Expired(1));
        }

        [Fact]
        public void IsRescueUnderWay_tracks_a_begun_bind_without_changing_the_outcome()
        {
            var rooms = Downed();
            Assert.False(rooms.IsRescueUnderWay(1));
            rooms.Begun(2, 1);
            Assert.True(rooms.IsRescueUnderWay(1));
            Assert.Empty(rooms.Expired(1));
            // A repeated Down must not drop the pending rescue.
            rooms.Down(1, "R", new ulong[] { 2 });
            Assert.True(rooms.IsRescueUnderWay(1));
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Freed, 1, "R", 3) }, rooms.Done(2, 1, 3));
            Assert.False(rooms.IsRescueUnderWay(1));
        }

        [Fact]
        public void Expired_news_for_a_remote_player_is_handled_by_the_guest()
        {
            // Regression guard (4.1.27): the guest must drop a partner's cocoon on Expired —
            // without it the Rebind cocoon stayed in the room and later on the map forever.
            string c = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindCoordinator.cs");
            Assert.Contains("if (kind == RebindCocoonKind.Expired)", c);
            Assert.Contains("if (expiredId != LocalId()) ForgetRemote(expiredId);", c);
            Assert.Contains("if (item.Kind == RebindCocoonKind.Expired)", c);
            Assert.Contains("if (item.Player != LocalId()) ForgetRemote(item.Player);", c);
            Assert.Contains("now - cocoon.SinceLocal > cocoon.WindowSeconds + 10.0", c);
            Assert.Contains("_rescuing != id && !_rooms.IsRescueUnderWay(id)", c);
        }

        [Fact]
        public void Rebind_look_never_copies_the_death_slash_as_a_cocoon()
        {
            // Regression guard (4.1.27): CopyCocoon used to fall back to HeroController.heroDeathPrefab
            // (the white/yellow death-slash burst). The frozen slash seen in game came from there
            // (or from retained slash objects); the look must use the corpse prefab or the
            // procedural cocoon only.
            string look = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/RebindLook.cs");
            int start = look.IndexOf("private static GameObject? CopyCocoon()", StringComparison.Ordinal);
            int end = look.IndexOf("private static bool Kept(Component c)", start, StringComparison.Ordinal);
            Assert.True(start > 0 && end > start);
            string copy = look.Substring(start, end - start);
            Assert.DoesNotContain("HeroController.SilentInstance.heroDeathPrefab", copy);
            Assert.Contains("ResolveCorpsePrefab()", copy);
            Assert.Contains("FallbackCocoon", look);
        }

        [Fact]
        public void Wallet_cocoon_does_not_tint_or_touch_the_own_cocoon_and_no_map_marker()
        {
            // 4.1.27 rolls back the 4.1.26 map markers / colour tint that broke the partner map icon.
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/WalletCocoonController.cs");
            Assert.DoesNotContain("MapCocoonMarker", c);
            Assert.DoesNotContain("WalletCocoonExtra", c);
            Assert.DoesNotContain("OwnCocoonColor", c);
            string core = ReadRepoFile("src/SilksongCoop.Core/Protocol/PacketType.cs");
            Assert.DoesNotContain("WalletCocoonExtra", core);
        }

        [Fact]
        public void Active_death_slash_is_swept_while_the_hero_is_alive()
        {
            // Regression guard (4.1.27): the frozen death burst is removed twice a second while
            // the hero is alive again, not only at the revive moment (the slash can appear later,
            // e.g. after a reconnect / suppressed death).
            string r = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/ReviveLifecycleCoordinator.cs");
            Assert.Contains("TickStaleDeathEffects();", r);
            Assert.Contains("private void TickStaleDeathEffects()", r);
            Assert.Contains("if (_spectator.IsActive) return;", r);
            Assert.Contains("_deathCoordinator.CurrentState != DeathState.Alive", r);
            Assert.Contains("DestroyLeftoverDeathEffects();", r);
            Assert.Contains("_nextDeathEffectSweepAt = Time.unscaledTime + 0.5f;", r);
        }

        [Fact]
        public void Router_logs_which_packet_was_rejected()
        {
            string r = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/IncomingPacketRouter.cs");
            Assert.Contains("private static void LogRejectedPacket(NetworkPeerId peer, ReadOnlySpan<byte> span)", r);
            Assert.Contains("rejected packet 0x", r);
            Assert.Contains("if ((_diagnosticsProvider()?.RejectedPackets ?? 0) > rejectedBefore)", r);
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

        [Fact]
        public void Expired_waits_for_a_begun_bind()
        {
            var rooms = Downed();
            rooms.Begun(2, 1);
            Assert.Empty(rooms.Expired(1));
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Freed, 1, "R", 3) }, rooms.Done(2, 1, 3));
        }

        [Fact]
        public void Failed_after_expiry_ends()
        {
            var rooms = Downed();
            rooms.Begun(2, 1);
            rooms.Expired(1);
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Ended, 1, "R", 0) }, rooms.Failed(2, 1));
        }

        [Fact]
        public void Failed_before_expiry_keeps_the_window()
        {
            var rooms = Downed();
            rooms.Begun(2, 1);
            Assert.Empty(rooms.Failed(2, 1));
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Ended, 1, "R", 0) }, rooms.Expired(1));
        }

        [Fact]
        public void Done_after_ended_gives_the_rescuer_their_heal_back()
        {
            var rooms = Downed();
            rooms.Expired(1);
            var news = Assert.Single(rooms.Done(2, 1, 3, "R"));
            Assert.Equal(new RebindNews(RebindCocoonKind.Failed, 2, "R", 3), news);
        }

        [Fact]
        public void A_second_rescuers_done_gets_its_heal_back()
        {
            var rooms = Downed(1, 2, 3);
            Assert.Equal(RebindCocoonKind.Freed, Assert.Single(rooms.Done(2, 1, 3, "R")).Kind);
            Assert.Equal(new RebindNews(RebindCocoonKind.Failed, 3, "R", 2), Assert.Single(rooms.Done(3, 1, 2, "R")));
        }

        [Fact]
        public void A_player_coming_in_hears_the_rooms_downs_with_their_time_gone()
        {
            double now = 100.0;
            var rooms = new RebindRooms(() => now);
            rooms.Down(1, "R", new ulong[] { 2 });
            rooms.Down(4, "Other", new ulong[] { 5 });
            now = 107.6;
            Assert.Equal(new RebindNews(RebindCocoonKind.Down, 1, "R", 0, 7), Assert.Single(rooms.DownsFor("R")));
            Assert.Empty(rooms.DownsFor("Empty"));
            rooms.Done(2, 1, 3, "R");
            Assert.Empty(rooms.DownsFor("R"));
        }

        [Fact]
        public void A_downed_player_cannot_rescue()
        {
            var rooms = Downed();
            rooms.Down(2, "R", new ulong[] { 3 });
            Assert.Empty(rooms.Begun(2, 1));
            Assert.Empty(rooms.Done(2, 1, 3));
            Assert.Contains((ulong)1, rooms.DownedIn("R"));
        }

        [Fact]
        public void Risen_frees_with_no_heal()
        {
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Freed, 1, "R", 0) }, Downed().Risen(1));
        }

        [Fact]
        public void Rescuer_leaving_with_a_pending_bind_counts_as_failed()
        {
            var rooms = Downed();
            rooms.Begun(2, 1);
            rooms.Expired(1);
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Ended, 1, "R", 0) }, rooms.Left(2));
        }

        [Fact]
        public void Recheck_with_no_one_up_ends_the_room()
        {
            var rooms = Downed();
            Assert.Equal(new[] { new RebindNews(RebindCocoonKind.Ended, 1, "R", 0) }, rooms.Recheck("R", None));
        }

        [Fact]
        public void Downed_player_leaving_is_dropped_quietly()
        {
            var rooms = Downed();
            Assert.Empty(rooms.Left(1));
            Assert.Empty(rooms.DownedIn("R"));
        }

        [Fact]
        public void Clear_forgets_everything()
        {
            var rooms = Downed();
            Assert.True(rooms.IsDowned(1));
            rooms.Clear();
            Assert.False(rooms.IsDowned(1));
            Assert.Empty(rooms.AllDowned());
        }

        #endregion

        #region Packet

        [Fact]
        public void RebindCocoon_Header_IsValidPacketType()
        {
            Assert.True(new PacketHeader(PacketType.RebindCocoon, NetworkChannels.World, 1, 0).IsValidPacketType);
        }

        [Fact]
        public void RebindCocoonPacket_Roundtrip_PreservesAllFields()
        {
            var original = new RebindCocoonPacket
            {
                Header = new PacketHeader(PacketType.RebindCocoon, NetworkChannels.World, 7, 123456),
                Kind = (byte)RebindCocoonKind.Freed,
                PlayerId = 0x0102030405060708UL,
                RescuerId = 0x1112131415161718UL,
                X = 12.5f,
                Y = -3.25f,
                Heal = 4,
                PassedSeconds = 12,
                WindowSeconds = 30f,
                SceneHash = unchecked((int)0xDEADBEEF),
                Flags = 0
            };

            Span<byte> buffer = stackalloc byte[RebindCocoonPacket.WireSize + 8];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            Assert.Equal(RebindCocoonPacket.WireSize, writer.Position);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = RebindCocoonPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(original.Header, roundtrip.Header);
            Assert.Equal(original.Kind, roundtrip.Kind);
            Assert.Equal(original.PlayerId, roundtrip.PlayerId);
            Assert.Equal(original.RescuerId, roundtrip.RescuerId);
            Assert.Equal(original.X, roundtrip.X);
            Assert.Equal(original.Y, roundtrip.Y);
            Assert.Equal(original.Heal, roundtrip.Heal);
            Assert.Equal(original.PassedSeconds, roundtrip.PassedSeconds);
            Assert.Equal(original.WindowSeconds, roundtrip.WindowSeconds);
            Assert.Equal(original.SceneHash, roundtrip.SceneHash);
            Assert.Equal(original.Flags, roundtrip.Flags);
            Assert.Equal(RebindCocoonKind.Freed, roundtrip.GetKind());
            Assert.True(RebindCocoonPacket.IsValid(in roundtrip));
        }

        [Fact]
        public void RebindCocoonPacket_IsValid_RejectsUnknownKindsAndNaN()
        {
            var valid = new RebindCocoonPacket { Kind = (byte)RebindCocoonKind.Down, X = 1f, Y = 2f };
            Assert.True(RebindCocoonPacket.IsValid(in valid));

            var badKind = valid;
            badKind.Kind = 200;
            Assert.False(RebindCocoonPacket.IsValid(in badKind));

            var nanX = valid;
            nanX.X = float.NaN;
            Assert.False(RebindCocoonPacket.IsValid(in nanX));

            var infY = valid;
            infY.Y = float.PositiveInfinity;
            Assert.False(RebindCocoonPacket.IsValid(in infY));

            var nanWindow = valid;
            nanWindow.WindowSeconds = float.NaN;
            Assert.False(RebindCocoonPacket.IsValid(in nanWindow));
        }

        [Fact]
        public void RebindCocoonPacket_Truncated_Deserialize_Throws()
        {
            Span<byte> buffer = stackalloc byte[RebindCocoonPacket.WireSize];
            var writer = new PacketWriter(buffer);
            new RebindCocoonPacket { Header = new PacketHeader(PacketType.RebindCocoon, NetworkChannels.World, 1, 0) }.Serialize(ref writer);
            byte[] truncated = writer.WrittenSpan.Slice(0, writer.Position - 4).ToArray();
            Assert.ThrowsAny<Exception>(() =>
            {
                var reader = new PacketReader(truncated);
                RebindCocoonPacket.Deserialize(ref reader);
            });
        }

        #endregion

        #region Death lifecycle integration (Core)

        [Fact]
        public void EnterDowned_needs_a_living_partner()
        {
            var coordinator = new DeathLifecycleCoordinator();
            var peer = Peer(2);
            coordinator.RegisterRemotePeer(peer);
            coordinator.OnRemotePartnerDied(peer, 0f, 0f);
            Assert.False(coordinator.EnterDowned(1f, 2f));
            Assert.Equal(DeathState.Alive, coordinator.CurrentState);
        }

        [Fact]
        public void EnterDowned_marks_the_player_downed_and_broadcasts_solo_death()
        {
            var coordinator = new DeathLifecycleCoordinator();
            var peer = Peer(2);
            coordinator.RegisterRemotePeer(peer);
            int outgoing = 0;
            coordinator.OnOutgoingDeathPacket += p => { if (p.EventType == DeathEventType.SoloDeathOccurred) outgoing++; };

            Assert.True(coordinator.EnterDowned(3f, 4f));
            Assert.Equal(DeathState.Downed, coordinator.CurrentState);
            Assert.True(coordinator.IsDowned);
            Assert.Equal(1, outgoing);

            // repeated death ticks do not re-enter or re-announce
            Assert.True(coordinator.EnterDowned(3f, 4f));
            Assert.Equal(1, outgoing);
        }

        [Fact]
        public void Downed_peer_is_not_alive_not_a_revive_target_and_not_up()
        {
            var coordinator = new DeathLifecycleCoordinator();
            var peer = Peer(2);
            coordinator.RegisterRemotePeer(peer);
            coordinator.OnRemotePartnerDowned(peer, 10f, 20f, 0f);

            Assert.True(coordinator.IsRemotePeerDowned(peer));
            Assert.False(coordinator.IsRemotePeerAlive(peer));
            Assert.False(coordinator.IsPartnerAlive);
            Assert.False(coordinator.TryGetReviveTarget(out _, out _, out _));

            coordinator.HandleRebindOutcome(peer, freed: true, heal: 2);
            Assert.False(coordinator.IsRemotePeerDowned(peer));
            Assert.True(coordinator.IsRemotePeerAlive(peer));
            Assert.True(coordinator.IsPartnerAlive);
            Assert.True(coordinator.TryGetReviveTarget(out var target, out float x, out float y));
            Assert.Equal(peer, target);
            Assert.Equal(10f, x);
            Assert.Equal(20f, y);
        }

        [Fact]
        public void Downed_local_player_loses_a_team_wipe_when_the_last_partner_dies()
        {
            var coordinator = new DeathLifecycleCoordinator();
            var peer = Peer(2);
            coordinator.RegisterRemotePeer(peer);
            Assert.True(coordinator.EnterDowned(0f, 0f));
            int wiped = 0;
            coordinator.OnTeamWipeTriggered += () => wiped++;

            coordinator.OnRemotePartnerDied(peer, 1f, 1f);

            Assert.Equal(DeathState.TeamWipe, coordinator.CurrentState);
            Assert.Equal(1, wiped);
        }

        [Fact]
        public void LeaveDowned_returns_to_alive_without_a_packet()
        {
            var coordinator = new DeathLifecycleCoordinator();
            coordinator.RegisterRemotePeer(Peer(2));
            Assert.True(coordinator.EnterDowned(0f, 0f));
            int outgoing = 0;
            coordinator.OnOutgoingDeathPacket += _ => outgoing++;

            coordinator.LeaveDowned();
            Assert.Equal(DeathState.Alive, coordinator.CurrentState);
            Assert.False(coordinator.IsDowned);
            Assert.Equal(0, outgoing);
        }

        [Fact]
        public void EndDownedAsDeath_releases_the_down_latch()
        {
            var coordinator = new DeathLifecycleCoordinator();
            coordinator.RegisterRemotePeer(Peer(2));
            Assert.True(coordinator.EnterDowned(0f, 0f));
            coordinator.EndDownedAsDeath();
            Assert.Equal(DeathState.Alive, coordinator.CurrentState);
            Assert.False(coordinator.IsDowned);
        }

        [Fact]
        public void HoldSpectatingCountdown_pauses_the_revive_timer()
        {
            var coordinator = new DeathLifecycleCoordinator();
            coordinator.OnLocalPlayerDied(0f, 0f);
            Assert.Equal(DeathState.Spectating, coordinator.CurrentState);
            float remaining = coordinator.RemainingSpectatorTime;
            Assert.True(remaining > 0f);

            coordinator.HoldSpectatingCountdown = true;
            coordinator.UpdateTick(remaining + 5f);
            Assert.Equal(DeathState.Spectating, coordinator.CurrentState);
            Assert.Equal(remaining, coordinator.RemainingSpectatorTime);

            coordinator.HoldSpectatingCountdown = false;
            coordinator.UpdateTick(remaining + 1f);
            Assert.Equal(DeathState.RespawningAtPartner, coordinator.CurrentState);
        }

        [Fact]
        public void TeamWipe_packet_clears_the_downed_peer_flag()
        {
            var coordinator = new DeathLifecycleCoordinator();
            var peer = Peer(2);
            coordinator.RegisterRemotePeer(peer);
            coordinator.OnRemotePartnerDowned(peer, 1f, 1f, 0f);

            coordinator.HandleDeathPacket(peer, new DeathLifecyclePacket
            {
                EventType = DeathEventType.TeamWipeOccurred,
                CoordinateX = 1f,
                CoordinateY = 1f,
                Epoch = 1
            });

            Assert.Equal(DeathState.TeamWipe, coordinator.CurrentState);
            Assert.False(coordinator.IsRemotePeerDowned(peer));
        }

        #endregion
    }
}
