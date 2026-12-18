namespace SilksongCoop.Core.Protocol
{
    /// <summary>
    /// Identifies the type of network packet in the co-op protocol.
    /// </summary>
    public enum PacketType : byte
    {
        // Player Replication (0x10 - 0x1F)
        TransformSync       = 0x10,
        ActionTrigger       = 0x11,

        // Vitals & Progression (0x20 - 0x2F)
        VitalsSync          = 0x20,
        PeerReady           = 0x21,
        /// <summary>Initial catch-up burst dispatched (additive marker, protocol v11).</summary>
        CatchUpComplete     = 0x22,

        // Economy & Inventory (0x30 - 0x3F)
        CurrencySync        = 0x30,
        ItemUnlock          = 0x31,
        ItemUnlockSync      = ItemUnlock,
        CurrencyReceipt     = 0x32,
        WalletSeed          = 0x33,
        /// <summary>Shop purchase grant: flags, saved item and upgrade parts bought in a shop.</summary>
        ShopPurchase        = 0x34,

        // Death & Respawn Lifecycle (0x40 - 0x4F)
        PlayerDeath         = 0x40,
        BenchCheckpointSync = 0x44,

        // World & Scene Synchronization (0x50 - 0x5F)
        SceneTransition     = 0x50,
        EnemySync           = 0x52,
        EnemySnapshot       = 0x53,
        WorldEvent          = 0x54,
        PersistentState     = 0x55,
        QuestState          = 0x56,
        /// <summary>Host boss PlayMaker FSM event relay (phases / attacks).</summary>
        BossFsmEvent        = 0x57,
        /// <summary>Enemy death drops replication (geo and item pickups).</summary>
        EnemyDropSync       = 0x58,
        /// <summary>Client boss FSM phase report to the host.</summary>
        BossFsmStateReport  = 0x59,
        /// <summary>Host authority snapshot of a BattleScene.</summary>
        BattleSceneSync     = 0x5A,
        /// <summary>Absolute stack counts of collectible items.</summary>
        CollectableStackSync = 0x5B,
        /// <summary>Global quest line progress (QuestCompletionData / QuestRumourData).</summary>
        QuestProgress       = 0x5C,
        /// <summary>Map reveal state (mapAllRooms and scenesMapped room set).</summary>
        MapProgress         = 0x5D,
        /// <summary>Boss defeat PlayerData flags and Silk Heart count (silkRegenMax).</summary>
        BossProgress        = 0x5E,
        /// <summary>Short gameplay signal between partners (call for help, danger, thanks).</summary>
        CoopSignal          = 0x5F,
        /// <summary>World unlocks: fast travel stations/tubes, map pins/markers and bench/cocoon scene sets.</summary>
        WorldUnlockSync     = 0x60
    }
}
