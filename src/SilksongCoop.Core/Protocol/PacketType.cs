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
        // 0x5F (CoopSignal, the removed F8 "call partner" ping) is retired and must not be reused.
        /// <summary>World unlocks: fast travel stations/tubes, map pins/markers and bench/cocoon scene sets.</summary>
        WorldUnlockSync     = 0x60,

        // Co-op social, rules and boss coordination (0x61 - 0x6F) — additive, protocol stays v15.
        /// <summary>Chat lines: player messages and host-broadcast system announcements.</summary>
        ChatMessage         = 0x61,
        /// <summary>Boss fight coordination: arena presence, wait-for-all state, go signal, boss HP scaling.</summary>
        BossCoop            = 0x62,
        /// <summary>Rebind rescue: a downed player's cocoon, the friend's Bind heal and the release.</summary>
        RebindCocoon        = 0x63,
        /// <summary>Session flow: waiting room presence, ready flags and the synchronised start signal.</summary>
        SessionFlow         = 0x64,
        /// <summary>Player look: chosen dress colour and display name shown to the other players.</summary>
        PlayerLook          = 0x65,
        /// <summary>Shared death wallet: a rosary cocoon every player sees and anyone can break.</summary>
        WalletCocoon        = 0x66,
        /// <summary>Shared cutscenes (memory scenes) and personal rides (Bellway, caravan).</summary>
        CutsceneRide        = 0x67,
        /// <summary>Host rules changed in chat: /set bosshp, bosshpfixed, bosswait, rebind*.</summary>
        HostRules           = 0x68,
        /// <summary>The host's current gameplay scene name (late-join teleport to the host's room).</summary>
        HostScene           = 0x69,
        /// <summary>Scene size (tilemap width/height) of a shared wallet cocoon's room for exact map markers.</summary>
        WalletCocoonExtra   = 0x6A
    }
}
