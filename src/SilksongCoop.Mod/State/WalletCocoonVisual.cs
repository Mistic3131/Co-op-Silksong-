using System;
using UnityEngine;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Marker component placed on this mod's look-only cocoon replica. It distinguishes the
    /// replica (owned and broken by the controller) from the game's own hero-corpse prefab
    /// that a dying player's game may also spawn when the room loads.
    /// </summary>
    public sealed class WalletCocoonVisual : MonoBehaviour
    {
        /// <summary>The cocoon id this replica represents.</summary>
        public Guid CocoonId;
    }
}
