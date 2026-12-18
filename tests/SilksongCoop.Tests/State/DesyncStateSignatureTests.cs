using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    public class DesyncStateSignatureTests
    {
        [Fact]
        public void StableSignature_IsDeterministic()
        {
            string a = DesyncStateSignature.BuildStable("Tut_02", maxHealth: 5, needleLevel: 0, maxSilkSpools: 9);
            string b = DesyncStateSignature.BuildStable("Tut_02", maxHealth: 5, needleLevel: 0, maxSilkSpools: 9);
            Assert.Equal(a, b);
        }

        [Fact]
        public void StableSignature_IgnoresCurrency()
        {
            // The same progression must hash identically no matter how much currency each
            // peer currently shows, so a wallet lag never reports a desync.
            string sig = DesyncStateSignature.BuildStable("Tut_02", 5, 0, 9);
            // Four stable fields only (scene|maxHealth|needle|maxSilk); no currency columns.
            Assert.Equal(4, sig.Split('|').Length);
            Assert.Equal("Tut_02|5|0|9", sig);
        }

        [Fact]
        public void StableSignature_ChangesWithProgression()
        {
            string baseSig = DesyncStateSignature.BuildStable("Tut_02", 5, 0, 9);
            Assert.NotEqual(DesyncStateSignature.BuildStable("Tut_02", 7, 0, 9), baseSig);
            Assert.NotEqual(DesyncStateSignature.BuildStable("Bone_01", 5, 0, 9), baseSig);
            Assert.NotEqual(DesyncStateSignature.BuildStable("Tut_02", 5, 1, 9), baseSig);
            Assert.NotEqual(DesyncStateSignature.BuildStable("Tut_02", 5, 0, 10), baseSig);
        }

        [Fact]
        public void StableSignature_ZeroesInventoryWhenNotShared()
        {
            string sig = DesyncStateSignature.BuildStable("Tut_02", maxHealth: 12, needleLevel: 3, maxSilkSpools: 22, shareInventory: false);
            Assert.Equal("Tut_02|0|0|0", sig);
        }

        [Fact]
        public void CountMismatchedFields_DetectsSceneVsUpgradeDrift()
        {
            string a = DesyncStateSignature.BuildStable("Tut_02", 5, 0, 9);
            string b = DesyncStateSignature.BuildStable("Tut_02", 7, 0, 9);
            Assert.Equal(1, DesyncStateSignature.CountMismatchedFields(a, b));
            Assert.Equal(0, DesyncStateSignature.CountMismatchedFields(a, a));
            Assert.Equal(-1, DesyncStateSignature.CountMismatchedFields(a, null));
        }
    }
}