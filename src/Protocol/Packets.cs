namespace TCAMultiplayer.Protocol
{
    // ═══════════════════════════════════════════════════════════════
    //  Lobby packets (60-79)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Lobby state packet — full state broadcast from host.
    /// </summary>
    public class LobbyStatePacket
    {
        public string HostName;
        public string MapName;
        public LobbySpawnType SpawnType;
        public bool GameStarted;
        public bool GameLoading;
        public bool AircraftCollisionsEnabled = true;
        public bool CampaignAllowCustomLoadouts;
        public bool CampaignRespawnEnabled = true;
        public TimeOfDay TimeOfDay = TimeOfDay.Morning;
        public MultiplayerGameMode GameMode = MultiplayerGameMode.FreeForAllDogfight;
        public int MaxPlayersTotal = 8;
        public int TeamCount = 2;
        public string CampaignName;
        public string CampaignMissionName;
        public string ArenaMissionName;
        public string CampaignDisplayName;
        public string CampaignMissionDisplayName;
        public string ArenaMissionDisplayName;
        public uint Revision;
        public LobbyPlayerInfo[] Players;
    }

    /// <summary>
    /// Player info within lobby.
    /// </summary>
    public class LobbyPlayerInfo
    {
        public ulong PeerId;
        public string PlayerName;
        public string SelectedAirfield;
        public string SelectedAircraft;
        public string SelectedLoadout;
        public bool IsReady;
        public bool IsLoaded;
        public bool IsHost;
        /// <summary>True after the player's mod manifest has been verified.</summary>
        public bool IsModsVerified;
        /// <summary>True while mod files are being synced from the host.</summary>
        public bool IsModSyncing;
        public MultiplayerTeam Team;

        /// <summary>
        /// True when the sender included mod compatibility fields in this
        /// lobby state. Older peers omit them, so receivers should preserve
        /// their local compatibility state instead of treating omitted fields
        /// as false.
        /// </summary>
        public bool HasModCompatibilityState;
    }

    /// <summary>
    /// Player joined lobby packet.
    /// </summary>
    public struct LobbyPlayerJoinedPacket
    {
        public ulong PeerId;
        public string PlayerName;
    }

    /// <summary>
    /// Player left lobby packet.
    /// </summary>
    public struct LobbyPlayerLeftPacket
    {
        public ulong PeerId;
    }

    /// <summary>
    /// Player ready state packet.
    /// </summary>
    public struct LobbyPlayerReadyPacket
    {
        public ulong PeerId;
        public bool IsReady;
    }

    /// <summary>
    /// Player team selection packet.
    /// </summary>
    public struct LobbyTeamSelectPacket
    {
        public ulong PeerId;
        public MultiplayerTeam Team;
    }

    /// <summary>
    /// Airfield selection packet.
    /// </summary>
    public struct LobbyAirfieldSelectPacket
    {
        public ulong PeerId;
        public string AirfieldName;
    }

    /// <summary>
    /// Aircraft selection packet.
    /// </summary>
    public struct LobbyAircraftSelectPacket
    {
        public ulong PeerId;
        public string AircraftName;
    }

    /// <summary>
    /// Loadout selection packet.
    /// </summary>
    public struct LobbyLoadoutSelectPacket
    {
        public ulong PeerId;
        public string LoadoutName;
    }

    /// <summary>
    /// Host rejected a respawn request; without this the requester waits
    /// forever on an approval that never comes.
    /// </summary>
    public struct RespawnDeniedPacket
    {
        public ulong PeerId;
        public string Reason;
    }

    /// <summary>
    /// Spawn settings packet (host only).
    /// </summary>
    public struct LobbySpawnSettingsPacket
    {
        public LobbySpawnType SpawnType;
        public string MapName;
    }

    /// <summary>
    /// Start game packet (host only).
    /// </summary>
    public struct LobbyStartGamePacket
    {
        public string MapName;
        public LobbySpawnType SpawnType;
        public TimeOfDay TimeOfDay;
        public MultiplayerGameMode GameMode;
        public string CampaignName;
        public string CampaignMissionName;
        public string ArenaMissionName;
    }

    /// <summary>
    /// Host-owned campaign mission selection packet.
    /// </summary>
    public struct CampaignMissionSelectPacket
    {
        public string CampaignName;
        public string CampaignMissionName;
        public string ArenaMissionName;
        public string MapName;
        public string DisplayName;
        public string CampaignDisplayName;
        public string ArenaDisplayName;
    }

    /// <summary>
    /// Host-owned Arena start packet for Campaign PvE.
    /// </summary>
    public struct CampaignMissionStartPacket
    {
        public string CampaignName;
        public string CampaignMissionName;
        public string ArenaMissionName;
        public string MapName;
        public string PlayerFaction;
        public string HomeBase;
        public string RecommendedAircraft;
        public string RecommendedLoadout;
        public string RecommendedAmmoBelt;
        public float StartTimeHours;
        public bool TimePasses;
        /// <summary>
        /// Host's current time-of-day in seconds when sending this packet. Clients
        /// use this to match the host's time from the start, avoiding a jarring
        /// transition when the first snapshot arrives.
        /// </summary>
        public float CurrentTimeSeconds;
    }

    public struct CampaignRuntimeSnapshotPacket
    {
        public uint Sequence;
        public int TicketsBlue;
        public int TicketsRed;
        public int PilotsAvailable;
        public bool IsMissionComplete;
        public byte CompletionReason;
        /// <summary>
        /// Host's current time-of-day in seconds (0-86400). Clients sync to this
        /// when TimePasses=true to avoid drift from staggered mission loads.
        /// </summary>
        public float CurrentTimeSeconds;
        public CampaignObjectiveState[] Objectives;
        public CampaignStrategicTargetState[] StrategicTargets;
    }

    public struct CampaignObjectiveState
    {
        public string ObjectiveName;
        public bool Completed;
        public bool Failed;
    }

    public struct CampaignStrategicTargetState
    {
        public string TargetName;
        public string FactionName;
        public byte Coalition;
        public float Strength;
        public float StrengthMax;
        public int Supply;
        public bool IsDisabled;
        public bool IsBeingCaptured;
    }

    public struct CampaignObjectiveEventPacket
    {
        public string ObjectiveName;
        public string DisplayName;
        public bool Completed;
        public bool Failed;
        public bool IsPrimary;
    }

    public struct CampaignAttritionEventPacket
    {
        public byte Coalition;
        public int Damage;
        public int CurrentTickets;
        public int MaxTickets;
    }

    public struct CampaignStrategicTargetEventPacket
    {
        public string TargetName;
        public string DisplayName;
        public string FactionName;
        public byte Coalition;
        public byte EventType;
        public float Strength;
        public float StrengthMax;
        public int Supply;
        public bool IsDisabled;
        public bool IsBeingCaptured;
    }

    public struct CampaignMissionCompletePacket
    {
        public bool Success;
        public byte Reason;
        public int TicketsBlue;
        public int TicketsRed;
        public int PilotsAvailable;
    }

    /// <summary>
    /// Per-turret aim/fire state carried by vehicle CampaignEntityStatePackets.
    /// Aim is the host turret's raw target position (offset from the vehicle in
    /// world axes) plus target velocity, so clients can rerun the native
    /// ballistic solution instead of acquiring their own targets.
    /// </summary>
    public struct TurretAimState
    {
        public const byte FlagEngaged = 0x01;
        public const byte FlagFiring = 0x02;
        public const byte FlagAirTarget = 0x04;
        public const byte FlagLauncherState = 0x08;
        public const byte FlagRadarState = 0x10;

        public byte Flags;
        public float AimOffsetX;
        public float AimOffsetY;
        public float AimOffsetZ;
        public float AimVelX;
        public float AimVelY;
        public float AimVelZ;
        public ushort LauncherMissiles;
        public bool RadarActive;
        public ulong RadarTargetId;

        public bool IsEngaged => (Flags & FlagEngaged) != 0;
        public bool IsFiring => (Flags & FlagFiring) != 0;
        public bool IsAirTarget => (Flags & FlagAirTarget) != 0;
    }

    public struct CampaignEntityStatePacket
    {
        public const byte EntityTypeAircraft = 1;
        public const byte EntityTypeVehicle = 2;

        public uint EntityId;
        public byte EntityType;
        public uint SequenceNumber;
        public string DataName;
        public string FactionName;
        // Coalition of the entity (cast of Falcon Coalition enum). Lets clients
        // pick the correct friendly/enemy faction when FactionName can't be resolved.
        public byte Coalition;
        public double PosX;
        public double PosY;
        public double PosZ;
        public float RotX;
        public float RotY;
        public float RotZ;
        public float RotW;
        public float VelX;
        public float VelY;
        public float VelZ;
        public float AngVelX;
        public float AngVelY;
        public float AngVelZ;
        public byte Flags;
        public float Timestamp;
        public bool IsAlive;
        // When IsAlive is false: true = killed (play destruction), false = merely
        // despawned/culled (remove quietly, no explosion).
        public bool Destroyed;
        // Vehicle entities only: per-turret aim/fire state (null or empty when
        // the vehicle has no turrets).
        public TurretAimState[] Turrets;
        public string AirDefenseFormation;
    }

    /// <summary>
    /// Loading complete packet.
    /// </summary>
    public struct LobbyLoadingCompletePacket
    {
        public ulong PeerId;
    }

    /// <summary>
    /// Spawn players packet (host sends when all loaded).
    /// </summary>
    public struct LobbySpawnPlayersPacket
    {
        public float Timestamp;
    }

    /// <summary>
    /// Respawn request packet.
    /// </summary>
    public struct LobbyRespawnRequestPacket
    {
        public ulong PeerId;
    }

    /// <summary>
    /// Welcome packet — host assigns PeerID to joining client.
    /// </summary>
    public struct LobbyWelcomePacket
    {
        public ulong AssignedPeerId;
        public string HostName;
    }

    // ═══════════════════════════════════════════════════════════════
    //  Mod compatibility packets (75-76)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Mod manifest packet — sent by client during handshake.
    /// </summary>
    public struct ModManifestPacket
    {
        public ulong PeerId;
        public byte[] ManifestData;
        public string ModVersion;
    }

    /// <summary>
    /// Mod compatibility result packet — sent by host after checking.
    /// </summary>
    public struct ModCompatibilityResultPacket
    {
        public ulong PeerId;
        public bool IsCompatible;
        public string RejectionReason;
        public string HostModVersion;
        public byte[] HostManifestData;
    }

    /// <summary>
    /// Mod sync request — sent by client after user accepts overwriting local mods.
    /// </summary>
    public struct ModSyncRequestPacket
    {
        public ulong PeerId;
        public string HostManifestHash;
    }

    /// <summary>
    /// Chunk of a host mod sync package. Package data is reassembled by TransferId.
    /// </summary>
    public struct ModSyncChunkPacket
    {
        public ulong PeerId;
        public uint TransferId;
        public int ChunkIndex;
        public int ChunkCount;
        public int TotalBytes;
        public byte[] ChunkData;
    }

    // ═══════════════════════════════════════════════════════════════
    //  State sync (10)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Aircraft state for network synchronization.
    /// High-frequency, most critical packet.
    /// </summary>
    public struct AircraftStatePacket
    {
        public ulong PlayerId;

        /// <summary>Sequence number for ordering (drop out-of-order packets).</summary>
        public uint SequenceNumber;

        /// <summary>
        /// Aircraft type for initial spawn. To save bandwidth it is only on the
        /// wire for early packets and periodically afterwards
        /// (PacketSerializer.ShouldSendAircraftType); deserialized packets carry
        /// null when it was omitted — consumers must fall back to session data.
        /// </summary>
        public string AircraftType;

        // Position (world space — doubles for precision with FloatingOrigin)
        public double PosX;
        public double PosY;
        public double PosZ;

        // Rotation (quaternion)
        public float RotX;
        public float RotY;
        public float RotZ;
        public float RotW;

        // Velocity
        public float VelX;
        public float VelY;
        public float VelZ;

        // Angular velocity
        public float AngVelX;
        public float AngVelY;
        public float AngVelZ;

        // Control state
        public float Throttle;     // 0-1
        public float Pitch;        // -1 to 1
        public float Roll;         // -1 to 1
        public float Yaw;          // -1 to 1
        public float NozzleAngle;  // VTOL nozzle angle in degrees

        // Physics and Aerodynamics
        // SpeedKIAS is NOT serialized: it is reconstructed on deserialize from
        // velocity magnitude (m/s → knots). Only drives remote animation
        // heuristics (flaps, swing wings), so the TAS approximation is fine.
        public float SpeedKIAS;    // Indicated Airspeed in Knots
        public float BrakeState;   // 0-1 Airbrake/Wheel brake (quantized to 1/255 on the wire)

        /// <summary>
        /// Packed boolean flags:
        /// bit 0 = Afterburner, bit 1 = GearDown, bit 2 = FlapsDown,
        /// bit 3 = IsFiring, bit 4 = IsFlareFiring, bit 5 = IsChaffFiring,
        /// bit 6 = IsNavMode, bit 7 = IsWeightOnWheels.
        /// </summary>
        public byte Flags;

        /// <summary>Timestamp for interpolation.</summary>
        public float Timestamp;

        // ── Flag helpers ─────────────────────────────────────────

        public bool Afterburner
        {
            get => (Flags & 0x01) != 0;
            set => Flags = (byte)(value ? Flags | 0x01 : Flags & ~0x01);
        }

        public bool GearDown
        {
            get => (Flags & 0x02) != 0;
            set => Flags = (byte)(value ? Flags | 0x02 : Flags & ~0x02);
        }

        public bool FlapsDown
        {
            get => (Flags & 0x04) != 0;
            set => Flags = (byte)(value ? Flags | 0x04 : Flags & ~0x04);
        }

        public bool IsFiring
        {
            get => (Flags & 0x08) != 0;
            set => Flags = (byte)(value ? Flags | 0x08 : Flags & ~0x08);
        }

        public bool IsFlareFiring
        {
            get => (Flags & 0x10) != 0;
            set => Flags = (byte)(value ? Flags | 0x10 : Flags & ~0x10);
        }

        public bool IsChaffFiring
        {
            get => (Flags & 0x20) != 0;
            set => Flags = (byte)(value ? Flags | 0x20 : Flags & ~0x20);
        }

        /// <summary>NavMode (gun safety) — when true, gun should not fire.</summary>
        public bool IsNavMode
        {
            get => (Flags & 0x40) != 0;
            set => Flags = (byte)(value ? Flags | 0x40 : Flags & ~0x40);
        }

        /// <summary>Weight on wheels — when true, plane is on ground.</summary>
        public bool IsWeightOnWheels
        {
            get => (Flags & 0x80) != 0;
            set => Flags = (byte)(value ? Flags | 0x80 : Flags & ~0x80);
        }
    }

    // ═══════════════════════════════════════════════════════════════
    //  Event packets (30-39)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Weapon fire event packet.
    /// </summary>
    public struct WeaponFirePacket
    {
        public ulong PlayerId;
        public byte WeaponType;     // 0 = Gun, 1 = Missile
        public byte WeaponIndex;    // Which hardpoint
        public ulong TargetId;      // For missiles with lock
    }

    /// <summary>
    /// Missile launch packet — sent when a missile is fired at target.
    /// Uses absolute (double-precision) coordinates for floating-origin sync.
    /// </summary>
    public struct MissileLaunchPacket
    {
        public ulong ShooterId;
        public ulong TargetId;
        public bool IsTracking;
        public string MissileType;  // e.g. "AIM-9L", "AIM-120"
        public byte SeekerType;     // 0 = IR, 1 = Radar, 2 = Unguided
        public double LaunchPosX;
        public double LaunchPosY;
        public double LaunchPosZ;
        public float LaunchDirX;
        public float LaunchDirY;
        public float LaunchDirZ;
        public int MissileInstanceId;
        // ShooterId is the authority peer; the weapon may belong to a campaign vehicle.
        public ulong OwnerTargetId;
        public bool HasFlightState;
        public float LaunchVelX, LaunchVelY, LaunchVelZ;
        public float SecondsSinceLaunch;

        public bool IsOwnedBy(ulong peerId) => ShooterId == peerId
            && (OwnerTargetId == 0 || OwnerTargetId == peerId);
    }

    /// <summary>
    /// Mid-flight missile update packet.
    /// </summary>
    public struct MissileUpdatePacket
    {
        public ulong ShooterId;
        public int MissileInstanceId;
        public ulong TargetId;
        public bool IsTracking;
    }

    /// <summary>
    /// Continuous missile position/velocity sync packet.
    /// Sent by the attacker at ~10Hz so the receiver can correct trajectory divergence.
    /// Uses absolute coordinates for floating-origin safety.
    /// </summary>
    public struct MissilePositionSyncPacket
    {
        public ulong ShooterId;
        public int MissileInstanceId;
        public double PosX;
        public double PosY;
        public double PosZ;
        public float VelX;
        public float VelY;
        public float VelZ;
        public bool IsActive;       // False = missile expired/exploded
        public byte RemovalReason;  // 0=unknown/legacy, 1=exploded, 2=native self-destruct
        public bool MotorActive;    // True while any native motor stage is still burning
        public bool HasFlightState;
        public float SecondsSinceLaunch;
        public float RotX, RotY, RotZ, RotW;
    }

    /// <summary>
    /// Radar lock packet — sent when locking/unlocking target (for RWR).
    /// </summary>
    public struct RadarLockPacket
    {
        public ulong LockerId;
        public ulong TargetId;
        public bool IsLocked;       // True = locked, False = lost lock
        public byte LockType;       // 0 = radar, 1 = IR
    }

    /// <summary>
    /// Bomb drop packet — sent when an unguided munition is released.
    /// Uses absolute (double-precision) coordinates for floating-origin sync.
    /// </summary>
    public struct BombDropPacket
    {
        public ulong ShooterId;
        public string BombType;     // Display name from StoreData (e.g. "Mk-82", "GBU-12")
        public int BombInstanceId;
        public double LaunchPosX;
        public double LaunchPosY;
        public double LaunchPosZ;
        public float VelX;
        public float VelY;
        public float VelZ;
        public float Timestamp;
        public bool IsActive;       // False = owner reports native destroy/explosion
        public byte RemovalReason;  // 0=unknown/legacy, 1=exploded/destroyed, 2=native self-destruct
    }

    // ═══════════════════════════════════════════════════════════════
    //  World destruction sync (37-38)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Crater spawn packet — syncs crater creation between clients.
    /// </summary>
    public struct CraterSpawnPacket
    {
        public double PosX;
        public double PosY;
        public double PosZ;
        public byte CraterSize;     // 0=Small, 1=Medium, 2=Large, 3=Huge, 4=Aircraft
    }

    /// <summary>
    /// Building destroy packet — syncs building destruction between clients.
    /// </summary>
    public struct BuildingDestroyPacket
    {
        public int BuildingInstanceId;
        public double PosX;
        public double PosY;
        public double PosZ;
        public string ObjectName;
        public byte TargetType;     // Falcon.Targeting.TargetType byte; 255 = unknown
        public byte ObjectKind;     // 0=unknown, 1=Building, 2=Vehicle, 3=Damageable
    }

    // ═══════════════════════════════════════════════════════════════
    //  Damage packets (40-43)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// How receivers should feed a reconstructed DamageSource into native
    /// Damageable APIs. Kept separate from the weapon category because guns,
    /// missiles, rockets, and direct bomb hits can all arrive as impacts.
    /// </summary>
    public static class DamageApplicationType
    {
        public const byte Impact = 0;
        public const byte Explosion = 2;
    }

    /// <summary>
    /// Best-known weapon source category for diagnostics and future
    /// scoring/UI paths. Authoritative numeric damage still comes from the
    /// DamageSource fields carried by DamagePacket.
    /// </summary>
    public static class DamageWeaponCategory
    {
        public const byte Unknown = 0;
        public const byte Gun = 1;
        public const byte Missile = 2;
        public const byte Bomb = 3;
        public const byte Rocket = 4;
        public const byte OtherMunition = 5;
    }

    /// <summary>
    /// Damage event packet — sent when attacker hits victim.
    /// Uses absolute (double-precision) coordinates for floating-origin sync.
    /// </summary>
    public struct DamagePacket
    {
        /// <summary>
        /// AttackerCampaignEntityId sentinel: the damage came from a locally
        /// simulated non-player source (AI missile/SAM/AAA/unresolvable owner).
        /// Receivers apply the damage unattributed — it never resolves to a
        /// campaign Target and never seeds player kill-credit paths. This is a
        /// value-level convention only; wire format and protocol version are
        /// unchanged (real entity ids start at 1 and never reach this value).
        /// </summary>
        public const uint NonPlayerAttackerCampaignEntityId = 0xFFFFFFFF;

        public ulong VictimId;
        public ulong AttackerId;
        public uint AttackerLifeId;
        public uint DamageSequence;
        public int Damage;
        public int Penetration;
        public int CriticalHitChance;
        public int MaxCriticalHits;
        public byte DamageType;     // DamageApplicationType: 0 = impact, 2 = explosion
        public byte WeaponCategory; // DamageWeaponCategory: gun/missile/bomb/rocket/etc.
        public double HitPosX;
        public double HitPosY;
        public double HitPosZ;
        public string WeaponName;
        public string HitPartName;  // damageable part hit on the shooter's clone
                                    // (backward-compat trailing field; may be empty)
        public string HitColliderPath; // collider transform path under the victim aircraft
                                       // (backward-compat trailing field; may be empty)
        public uint VictimCampaignEntityId;   // non-zero for host-owned Campaign PvE AI entities
        public uint AttackerCampaignEntityId; // non-zero when host-owned Campaign PvE AI caused damage
    }

    /// <summary>
    /// Part destruction packet — broadcast by the victim when one of their
    /// damageable parts (wing, stabilizer, engine cowl, ...) breaks off, so
    /// every peer can shear the same part off their clone.
    /// TODO(protocol-bump): the wire format is name-only. Add a stable part
    /// index (e.g. sibling index within same-named matches at hook time) so
    /// duplicate-named twins resolve identically on every peer — today
    /// enumeration order picks which twin detaches first, which may differ
    /// per client; part COUNT converges but visuals can diverge for the
    /// rest of the life.
    /// </summary>
    public struct PartDestroyedPacket
    {
        public ulong VictimId;
        public string PartName;
    }

    /// <summary>
    /// Kill confirmation packet — sent by the destroyed player to confirm who killed them.
    /// Both sides use this to update their scoreboard.
    /// </summary>
    public struct KillConfirmPacket
    {
        public ulong KillerId;
        public ulong VictimId;
        public uint DeathSequence;
        public string WeaponName;
    }

    /// <summary>
    /// Death confirmation packet for uncredited deaths (terrain, water, self).
    /// Both sides use this to keep death counters and remote despawn state in sync.
    /// </summary>
    public struct AircraftDestroyedPacket
    {
        public ulong VictimId;
        public uint DeathSequence;
        public string Reason;
    }

    /// <summary>
    /// Native victim-authoritative death report. Sent by the aircraft owner to the host.
    /// The host validates/dedupes it and rebroadcasts a ScoreEvent.
    /// </summary>
    public struct DeathReportPacket
    {
        /// <summary>
        /// Reason used when the pilot ejected: the aircraft is lost but the
        /// pilot survives (native: no pilot death, no campaign pilot cost).
        /// Travels in the existing Reason string — no packet format change.
        /// </summary>
        public const string ReasonEjected = "ejected";

        /// <summary>True when the reason marks a survivable ejection rather than a pilot death.</summary>
        public static bool IsEjectionReason(string reason)
        {
            return string.Equals(reason, ReasonEjected, System.StringComparison.OrdinalIgnoreCase);
        }

        public ulong VictimId;
        public ulong KillerId;
        public uint LifeId;
        public string WeaponName;
        public string Reason;
    }

    /// <summary>
    /// Host-authoritative score event. Clients update scoreboards only from this packet.
    /// </summary>
    public struct ScoreEventPacket
    {
        /// <summary>
        /// Sentinel VictimId marking a host-credited campaign AI/entity kill
        /// (no player victim). LifeId carries the campaign entity id and
        /// Reason carries "<targetTypeCode>:<victimName>" — no packet format
        /// or protocol version change. Peers without campaign-kill support
        /// drop the packet as an unknown victim.
        /// </summary>
        public const ulong CampaignVictimSentinelId = ulong.MaxValue;

        public ulong VictimId;
        public ulong KillerId;
        public uint LifeId;
        public string WeaponName;
        public string Reason;

        /// <summary>Pack a campaign kill's target type + display name into the existing Reason string.</summary>
        public static string EncodeCampaignReason(byte targetTypeCode, string victimName)
        {
            return targetTypeCode.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ":" + (victimName ?? string.Empty);
        }

        /// <summary>
        /// Parse a campaign-kill Reason. Malformed input degrades gracefully:
        /// the whole string becomes the victim name with type code 0.
        /// </summary>
        public static bool TryDecodeCampaignReason(string reason, out byte targetTypeCode, out string victimName)
        {
            targetTypeCode = 0;
            victimName = reason ?? string.Empty;
            if (string.IsNullOrEmpty(reason))
                return false;

            int split = reason.IndexOf(':');
            if (split <= 0)
                return false;

            if (!byte.TryParse(
                    reason.Substring(0, split),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out targetTypeCode))
            {
                targetTypeCode = 0;
                return false;
            }

            victimName = reason.Substring(split + 1);
            return true;
        }
    }

    /// <summary>
    /// Aircraft collision packet — sent by host when two aircraft collide.
    /// Uses host-authority model for collision detection and damage calculation.
    /// </summary>
    public struct AircraftCollisionPacket
    {
        public ulong PlayerA;
        public ulong PlayerB;

        // Collision position (absolute coordinates)
        public double PosX;
        public double PosY;
        public double PosZ;

        // Collision normal (direction from A to B)
        public float NormalX;
        public float NormalY;
        public float NormalZ;

        public int DamageA;
        public int DamageB;
        public float RelativeSpeed;
    }

    // ═══════════════════════════════════════════════════════════════
    //  Game state packets (50-56)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Aircraft changed packet — sent when respawning or changing aircraft.
    /// </summary>
    public struct AircraftChangedPacket
    {
        public ulong PlayerId;
        public string AircraftType; // e.g. "F-16", "AV-8B"
        public bool IsAlive;
        public string LoadoutName;  // backward-compat trailing field (may be empty)
    }

    // ═══════════════════════════════════════════════════════════════
    //  Explosion / VFX sync (78-79)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Explosion sync packet — sent when a munition explodes locally
    /// so the remote player sees the explosion VFX and blast effects.
    /// </summary>
    public struct ExplosionSyncPacket
    {
        public ulong ShooterId;
        public double PosX;
        public double PosY;
        public double PosZ;
        public float BlastRadius;
        public int ImpactDamage;
        public string WeaponName;
        public string EffectPath;       // Asset path for explosion effect prefab
        public byte ExplosionType;      // 0 = standard, 1 = large/bomb, 2 = nuke/massive
        public byte ImpactSurface;      // 0 = air, 1 = ground/terrain, 2 = water
    }

    /// <summary>
    /// Aircraft destruction VFX packet — sent when a player's aircraft is destroyed
    /// so the remote player sees the explosion/impact visual effect.
    /// Sent by the victim; received by the shooter who has the remote clone.
    /// </summary>
    public struct AircraftDestructionVfxPacket
    {
        /// <summary>
        /// DestructionReason value meaning the pilots ejected. The native
        /// UniAircraft.DestructionReason enum tops out at Water = 3; receivers
        /// that predate this value clamp it back into the native range.
        /// </summary>
        public const byte ReasonPilotsEjected = 4;

        /// <summary>
        /// DestructionReason value meaning the victim's aircraft entered the
        /// critical burn phase but has not exploded yet (native HP not at 0):
        /// clones should burn and fall, not detonate. Reasons 0-3 mean the
        /// aircraft fully exploded with that native reason.
        /// </summary>
        public const byte ReasonCriticalBurning = 5;

        public ulong VictimId;
        public double PosX;
        public double PosY;
        public double PosZ;
        public float RotX;
        public float RotY;
        public float RotZ;
        public float RotW;
        public byte DestructionReason;  // 0 = Air, 1 = GroundSoft, 2 = GroundHard, 3 = Water, 4 = PilotsEjected
        public float VelX;              // world-space velocity at death so the wreck/husk
        public float VelY;              // keeps moving on remote screens
        public float VelZ;              // (backward-compatible trailing fields)
    }
}
