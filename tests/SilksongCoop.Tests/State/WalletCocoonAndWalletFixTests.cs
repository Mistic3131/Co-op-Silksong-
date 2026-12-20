using System;
using System.IO;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Regression guards for the shared wallet cocoon visibility fixes (4.1.24 coopfix42):
    /// catch-up Spawn acceptance, adoption of an existing local cocoon, the "Return Cocoon"
    /// item break path and the ready-gated resend.
    /// </summary>
    public class WalletCocoonAndWalletFixTests
    {
        [Fact]
        public void PoolAfterDeath_NeverReturnsNegative()
        {
            Assert.Equal(0, SilksongCoop.Core.State.WalletCocoonRule.PoolAfterDeath(5, 5, -1));
            Assert.Equal(8, SilksongCoop.Core.State.WalletCocoonRule.PoolAfterDeath(3, 5, 8));
            Assert.Equal(8, SilksongCoop.Core.State.WalletCocoonRule.PoolAfterDeath(3, 5, 100));
        }

        [Fact]
        public void WalletCocoon_AcceptsSpawnFromOtherSessionPeer_WhenOwnerIsInSession()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/WalletCocoonController.cs");
            Assert.Contains("if (packet.Owner != peer.Value && !IsSessionOwner(session, packet.Owner)) return;", c);
            Assert.Contains("private static bool IsSessionOwner(CoopSessionState session, ulong owner)", c);
            Assert.Contains("if (peers[i].Value == owner) return true;", c);
            Assert.Contains("if (session.LocalPeerId.HasValue && session.LocalPeerId.Value.Value == owner) return true;", c);
        }

        [Fact]
        public void WalletCocoon_AdoptsExistingLocalCocoonOncePerConnection_AndWaitsForPeerReady()
        {
            string c = ReadRepoFile("src/SilksongCoop.Mod/State/WalletCocoonController.cs");
            Assert.Contains("AdoptExistingLocalCocoon(plugin, session);", c);
            Assert.Contains("private static void AdoptExistingLocalCocoon(SilksongCoopPlugin plugin, CoopSessionState session)", c);
            Assert.Contains("if (_localCocoonChecked || !plugin.IsSaveReady) return;", c);
            Assert.Contains("string scene = pd.HeroCorpseScene ?? string.Empty;", c);
            Assert.Contains("int amount = pd.HeroCorpseMoneyPool;", c);
            Assert.Contains("Convert.ToBase64String(pd.HeroCorpseMarkerGuid)", c);
            Assert.Contains("Announcing existing local cocoon", c);
            Assert.Contains("_localCocoonChecked = false;", c);
            // Catch-up is sent only once currency sharing with the peer is live, and the packet is validated.
            Assert.Contains("if (handshake == null || !handshake.CanShareWith(peer, SaveSharing.Currency)) continue;", c);
            Assert.Contains("if (WalletCocoonPacket.Validate(packet) && !SendTo(transport, peer, packet)) allSent = false;", c);
            Assert.Contains("if (!WalletCocoonPacket.Validate(packet)) return;", c);
        }

        [Fact]
        public void WalletCocoon_BreakHook_WorksWhenCorpseFieldsAlreadyClearedByReturnCocoonItem()
        {
            string h = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WalletCocoonHooks.cs");
            int start = h.IndexOf("public static void CocoonBrokenPrefix()", StringComparison.Ordinal);
            int end = h.IndexOf("public static void CocoonBrokenPostfix()", start, StringComparison.Ordinal);
            Assert.True(start > 0 && end > start);
            string prefix = h.Substring(start, end - start);
            Assert.DoesNotContain("string.IsNullOrEmpty(pd.HeroCorpseScene)", prefix);
            Assert.Contains("_vanillaBreakValid = WalletCocoonController.HasLocalCocoon();", prefix);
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
