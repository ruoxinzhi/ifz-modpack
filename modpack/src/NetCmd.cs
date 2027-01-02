using System;
using System.Collections.Generic;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Command set the client (shadow commander) may issue. Every command is
    /// executed by the HOST against the real world - the client never touches
    /// state directly, which keeps one authoritative save and prevents forks.
    /// All effects land on hooks with verified consumers:
    /// TargetHandler.SetTarget (native targeting), the affiliation table
    /// (hostile/neutral), and the horde-pressure multiplier behind
    /// SwarmSpawner.GetAggroPoints.
    /// </summary>
    public static class NetCmd
    {
        public const byte Raid = 1;        // order a commanded group to attack the player HQ
        public const byte Strike = 2;      // order it at a player structure near a world point
        public const byte Tide = 3;        // horde pressure multiplier (0.5 - 3.0)
        public const byte Pact = 4;        // 0 = hostile (backstab), 1 = neutral (truce)
        public const byte Recall = 5;      // stand down: clear the group's target
        public const byte Build = 6;       // order a B-colony building (ledger pays)
        public const byte Gift = 7;        // transfer supplies between the colonies
        public const byte SquadCreate = 8; // spawn one of B's squads
        public const byte SquadMove = 9;   // native MoveOrder
        public const byte SquadAttack = 10;// SetTarget another group
        public const byte Adopt = 11;      // claim an existing city building
        public const byte PartialAdapt = 12;// claim part of one (the drag-a-floor flow)
        public const byte ClaimBase = 13;  // claim / reclaim a building as a coop HQ
        public const byte SquadRecruit = 14;// train a squad at a barracks (native path)
        public const byte TruceSeat = 15;  // set the relation between my seat and one other
        public const byte Trade = 16;      // send a convoy: give X, ask for Y on the way home
        public const byte Contribute = 17; // put supplies into the shared room order
        public const byte TimeSpeed = 18;  // native pause/speed intent, host adjudicated
        public const byte SquadIntent = 19;
        public const byte OfferAlliance = 20;
        public const byte AcceptAlliance = 21;
        public const byte LeaveAlliance = 22;
        public const byte RecallConvoy = 23;
        public const byte StructureIntent = 24;
        public const byte FactionDecision = 25;
        public const byte WorkIntent = 26;
        public const byte AreaWorkIntent = NetAreaWorks.CommandKind;
        public const byte VehicleIntent = NetVehicleRepairs.CommandKind;
        public const byte ConstructionIntent = NetConstructionOrders.CommandKind;
        public const byte PowerIntent = NetPower.CommandKind;
        public const byte TradeDecision = 31;

        public static NetMessage EncWorkIntent(NetWorkOrders.Intent intent, ushort command)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(WorkIntent)
                .Text(intent.Key).Text(intent.Slot).I32(intent.Generation).U8(intent.Kind).I32(intent.Amount).Bool(intent.All).Build());
        }
        public const byte SquadRename = 32;
        public const byte InspectPerson = 33;
        public const byte GameplayAction = 34;
        public const byte GameplayPlacement = 35;
        public const byte LootDiscard = 37;

        public static NetMessage EncInspectPerson(string personId, ushort command)
        { return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(InspectPerson).Text(personId).Build()); }

        public static NetMessage EncGameplayAction(byte action, int handle, ushort command)
        { return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(GameplayAction).U8(action).I32(handle).Build()); }

        public static NetMessage EncGameplayPlacement(byte action, int handle, Vector3 position, ushort command)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(GameplayPlacement)
                .U8(action).I32(handle).I32(NetFixed.FromMeters(position.x))
                .I32(NetFixed.FromMeters(position.y)).I32(NetFixed.FromMeters(position.z)).Build());
        }

        public static NetMessage EncLootDiscard(string target, string person, string resource, float amount, ushort command)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(LootDiscard)
                .Text(target ?? "").Text(person ?? "").Text(resource ?? "").F32(amount).Build());
        }

        public static NetMessage EncGameplayPlacementCancel(int handle, ushort command)
        {
            return EncGameplayPlacement(2, handle, Vector3.zero, command);
        }

        public static bool DecGameplayPlacement(byte[] payload, out byte action, out int handle, out Vector3 position)
        {
            action = 0;
            handle = 0;
            position = Vector3.zero;
            if (payload == null || payload.Length != 20) return false;
            try
            {
                NetReader reader = new NetReader(payload);
                reader.U16();
                if (reader.U8() != GameplayPlacement) return false;
                action = reader.U8();
                handle = reader.I32();
                position = new Vector3(NetFixed.ToMeters(reader.I32()),
                    NetFixed.ToMeters(reader.I32()), NetFixed.ToMeters(reader.I32()));
                return action <= 2 && handle > 0 && !reader.HasMore();
            }
            catch (Exception) { return false; }
        }

        public static NetMessage EncSquadRename(int handle, string name, ushort command)
        { return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(SquadRename).I32(handle).Text(name).Build()); }

        public static NetMessage EncFactionDecision(byte faction, int issuedDay, byte choice, ushort command)
        { return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(FactionDecision).U8(faction).I32(issuedDay).U8(choice).Build()); }

        public static NetMessage EncStructureIntent(NetStructureOrders.Intent intent, ushort command)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(StructureIntent)
                .U8(intent.Kind).Text(intent.Key).Text(intent.Recipe).Bool(intent.All).Build());
        }

        public static NetMessage EncSquadIntent(NetOrders.Intent intent, ushort command)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(command).U8(SquadIntent)
                .U8(intent.Kind).I32(intent.Handle).I32(intent.TargetHandle).Text(intent.StructureKey)
                .I32(NetFixed.FromMeters(intent.X)).F32(intent.Y).I32(NetFixed.FromMeters(intent.Z))
                .F32(intent.Radius).Text(intent.Weapon ?? "").Bool(intent.Queued).Build());
        }

        /// <summary>Which command a payload carries (the header is cmdId + kind).</summary>
        public static byte KindOf(byte[] payload)
        {
            if (payload == null || payload.Length < 3) return 0;
            NetReader r = new NetReader(payload);
            r.U16();
            return r.U8();
        }

        /// <summary>
        /// Orders the guest may carry out on its own copy at once.
        ///
        /// These two only start or stop the guest's own troops: both machines already
        /// hold the same group and the same destination, the host receives the very same
        /// order, and the destination stream overwrites a wrong guess within half a
        /// second - so acting locally is free and saves a round trip.
        ///
        /// Everything that decides life, death, money or ownership stays host-only:/n        /// a local combat roll would be a second, different answer with nothing to
        /// arbitrate it.
        /// </summary>
        /// <summary>Handle and destination of a move order, for local bookkeeping.</summary>
        public static bool PeekMove(byte[] payload, out int handle, out float x, out float z)
        {
            handle = 0;
            x = z = 0f;
            // U16 cmd id + U8 kind + I32 handle + I32 x + I32 z = 15 bytes; a shorter
            // payload used to pass this guard and then throw inside the reader.
            if (payload == null || payload.Length < 15) return false;
            NetReader r = new NetReader(payload);
            r.U16();
            if (r.U8() != SquadMove) return false;
            handle = r.I32();
            x = NetFixed.ToMeters(r.I32());
            z = NetFixed.ToMeters(r.I32());
            return true;
        }

        public static bool IsLocalSafe(byte kind)
        {
            return kind == SquadMove || kind == Recall;
        }

        public static string Name(byte type)
        {
            switch (type)
            {
                case Raid: return "raid";
                case Strike: return "strike";
                case Tide: return "tide";
                case Pact: return "pact";
                case Recall: return "recall";
                case Build: return "build";
                case Gift: return "gift";
                case SquadCreate: return "squad create";
                case SquadMove: return "squad move";
                case SquadAttack: return "squad attack";
                case Adopt: return "adopt";
                case PartialAdapt: return "partial adapt";
                case ClaimBase: return "claim base";
                case SquadRecruit: return "squad recruit";
                case TruceSeat: return "truce seat";
                case Trade: return "trade";
                case TradeDecision: return "trade decision";
                case RecallConvoy: return "recall convoy";
                case StructureIntent: return "structure operation";
                case FactionDecision: return "faction decision";
                case WorkIntent: return "workforce arrangement";
                case AreaWorkIntent: return "area work";
                case VehicleIntent: return "vehicle operation";
                case ConstructionIntent: return "construction operation";
                case SquadRename: return "squad rename";
                case InspectPerson: return "inspect person";
                case GameplayAction: return "colony gameplay operation";
                case GameplayPlacement: return "colony map placement";
                case Contribute: return "contribute";
                case OfferAlliance: return "offer alliance";
                case AcceptAlliance: return "accept alliance";
                case LeaveAlliance: return "leave alliance";
                default: return "unknown";
            }
        }

        // ------------------------------------------------------- encoders

        public static NetMessage EncRaid(int groupHandle, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Raid).I32(groupHandle).Build());
        }

        // EncStrike was removed: nothing in the UI ever produced it, and the host env
        // deliberately leaves ResolveStructureNear null, so the case below can only
        // answer "not available". The wire id stays reserved.

        public static NetMessage EncContribute(float amount, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Contribute).F32(amount).Build());
        }

        public static NetMessage EncRecallConvoy(ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(RecallConvoy).Build());
        }

        public static NetMessage EncTrade(string target, string give, float giveAmount,
                                          string want, float wantAmount, ushort cmdId)
        {
            return EncTrade(target, give, giveAmount, want, wantAmount, 0, cmdId);
        }

        /// <summary>With an explicit escort squad handle (0 = nearest squad).</summary>
        public static NetMessage EncTrade(string target, string give, float giveAmount,
                                          string want, float wantAmount, int escort, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Trade).Text(target ?? "")
                .Text(give ?? "").F32(giveAmount)
                .Text(want ?? "").F32(wantAmount).I32(escort).Build());
        }

        public static NetMessage EncTruceSeat(string owner, bool truce, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(TruceSeat).Text(owner ?? "").Bool(truce).Build());
        }

        public static NetMessage EncAlliance(byte kind, string owner, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(kind).Text(owner ?? "").Build());
        }

        public static NetMessage EncTide(float multiplier, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Tide).F32(multiplier).Build());
        }

        public static NetMessage EncPact(bool truce, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Pact).Bool(truce).Build());
        }

        public static NetMessage EncRecall(int groupHandle, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Recall).I32(groupHandle).Build());
        }

        public static NetMessage EncBuild(string draftId, string kind, float x, float z, ushort cmdId,
                                          float rotation = 0f, float scaleX = 1f)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Build).Text(draftId ?? "").Text(kind ?? "")
                .I32(NetFixed.FromMeters(x)).I32(NetFixed.FromMeters(z))
                .F32(rotation).F32(scaleX).Build());
        }

        public static NetMessage EncAdopt(string draftId, float x, float z, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Adopt).Text(draftId ?? "")
                .I32(NetFixed.FromMeters(x)).I32(NetFixed.FromMeters(z)).Build());
        }

        /// <summary>The drag-a-floor claim: building, blueprint, style and the dragged share.</summary>
        public static NetMessage EncPartialAdapt(string draftId, string buildingId,
                                                 bool horizontal, float value, bool extra,
                                                 ushort cmdId, float length = 0f, float rotation = 0f)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(PartialAdapt).Text(draftId ?? "").Text(buildingId ?? "")
                .Bool(horizontal).F32(value).Bool(extra).F32(length).F32(rotation).Build());
        }

        /// <summary>Read a partial-adapt order back (asserted offline).</summary>
        public static bool DecPartialAdapt(byte[] payload, out string draftId,
                                           out string buildingId, out bool horizontal,
                                           out float value, out bool extra)
        {
            draftId = "";
            buildingId = "";
            horizontal = false;
            value = 0f;
            extra = false;
            if (payload == null || payload.Length < 3) return false;
            NetReader r = new NetReader(payload);
            r.U16();
            if (r.U8() != PartialAdapt) return false;
            draftId = r.Text();
            buildingId = r.Text();
            horizontal = r.Bool();
            value = r.F32();
            extra = r.Bool();
            return true;
        }

        /// <summary>Claim (or reclaim) a building as a coop headquarters.</summary>
        public static NetMessage EncClaimBase(float x, float z, string owner, float partial, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(ClaimBase)
                .I32(NetFixed.FromMeters(x)).I32(NetFixed.FromMeters(z))
                .Text(owner ?? "").F32(partial).Build());
        }

        public static NetMessage EncClaimSelected(string key, float x, float z, string owner,
                                                 float partial, bool horizontal, ushort cmdId,
                                                 float length = 0f, float rotation = 0f)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(cmdId).U8(ClaimBase)
                .I32(NetFixed.FromMeters(x)).I32(NetFixed.FromMeters(z))
                .Text(owner ?? "").F32(partial).Text(key ?? "").Bool(horizontal).F32(length).F32(rotation).Build());
        }

        public static NetMessage EncTimeSpeed(byte speed, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(cmdId)
                .U8(TimeSpeed).U8(speed).Build());
        }

        /// <summary>
        /// Train a squad at the barracks nearest a world point (native pipeline). Carries
        /// the same three choices the vanilla panel makes - weapon, gear and the skill
        /// list - so a guest pressing the real "create squad" button gets exactly the
        /// squad it asked for, not a house default.
        /// </summary>
        public static NetMessage EncSquadRecruit(float x, float z, string owner,
            int weapon, int gear, int[] skills, ushort cmdId)
        {
            return EncSquadRecruit(x, z, owner, weapon, gear, skills, -1, cmdId);
        }

        /// <summary>
        /// Same, plus the panel's training flag (1 = skill-training confirm, 0 = basic create).
        /// It travels as one trailing byte after the skill list, so a host from the previous
        /// build reads the order exactly as before; -1 (unknown) writes nothing at all.
        /// </summary>
        public static NetMessage EncSquadRecruit(float x, float z, string owner,
            int weapon, int gear, int[] skills, int training, ushort cmdId)
        {
            NetWriter w = new NetWriter()
                .U16(cmdId).U8(SquadRecruit)
                .I32(NetFixed.FromMeters(x)).I32(NetFixed.FromMeters(z))
                .Text(owner ?? "")
                .I32(weapon).I32(gear);
            int count = skills == null ? 0 : skills.Length;
            if (count > 32) count = 32;          // the panel never offers more than a handful
            w.U8((byte)count);
            for (int i = 0; i < count; i++) w.I32(skills[i]);
            if (training >= 0) w.U8((byte)(training != 0 ? 1 : 0));
            return new NetMessage(NetMsg.Command, w.Build());
        }

        /// <summary>Old four-field order: keep the overload so callers that only know a point still work.</summary>
        public static NetMessage EncSquadRecruit(float x, float z, string owner, ushort cmdId)
        {
            return EncSquadRecruit(x, z, owner, -1, -1, null, cmdId);
        }

        public static NetMessage EncGift(string resource, float amount, bool hostToClient, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(Gift).Text(resource ?? "").F32(amount).Bool(hostToClient).Build());
        }

        public static NetMessage EncTradeDecision(string offerId, NetTradeConsent.Decision choice, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(cmdId).U8(TradeDecision)
                .Text(offerId ?? "").U8((byte)choice).Build());
        }

        public static NetMessage EncSquadCreate(string draftName, float x, float z, int count, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(SquadCreate).Text(draftName ?? "")
                .I32(NetFixed.FromMeters(x)).I32(NetFixed.FromMeters(z)).I32(count).Build());
        }

        public static NetMessage EncSquadMove(int handle, float x, float z, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(SquadMove).I32(handle)
                .I32(NetFixed.FromMeters(x)).I32(NetFixed.FromMeters(z)).Build());
        }

        public static NetMessage EncGroundMove(NetOrders.GroundMove move, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter().U16(cmdId).U8(SquadMove).I32(move.Handle)
                .I32(NetFixed.FromMeters(move.X)).I32(NetFixed.FromMeters(move.Z))
                .Bool(move.Queued).Bool(move.Offroad).F32(move.Y).I32(NetFixed.FromMeters(move.MouseX))
                .F32(move.MouseY).I32(NetFixed.FromMeters(move.MouseZ)).Bool(move.CheckLoop).Build());
        }

        public static NetMessage EncSquadAttack(int handle, int targetHandle, ushort cmdId)
        {
            return new NetMessage(NetMsg.Command, new NetWriter()
                .U16(cmdId).U8(SquadAttack).I32(handle).I32(targetHandle).Build());
        }

        /// <summary>Batch of structure changes for the peer's copy of the world.</summary>
        /// <summary>Per-person positions: the guest drives its own copies of these people.</summary>
        /// <summary>Squad destinations: the guest walks its own squads to these.</summary>
        /// <summary>One wave: its identity and the exact groups it is made of.</summary>
        public static NetMessage EncWave(WaveState wave)
        {
            NetWriter w = new NetWriter();
            w.Text(wave == null ? "" : (wave.Id ?? ""));
            int count = wave == null ? 0 : wave.Groups.Count;
            w.U16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                WaveGroup g = wave.Groups[i];
                w.Text(g.HostGroupId ?? "").Text(g.Draft ?? "")
                 .I32(NetFixed.FromMeters(g.X)).I32(NetFixed.FromMeters(g.Z))
                 .U16((ushort)Math.Max(0, g.Members))
                 .Var(NetPeerRegistry.SlotOf(g.TargetOwner)).Bool(g.Virtual);
            }
            if (wave.Partial)
            {
                if (wave.Retired.Count > 4096) throw new InvalidOperationException("too many retired wave groups");
                w.Bool(true).U16((ushort)wave.Retired.Count);
                foreach (string id in wave.Retired)
                {
                    if (string.IsNullOrEmpty(id) || id.Length > 256) throw new InvalidOperationException("invalid retired wave group");
                    w.Text(id);
                }
            }
            return new NetMessage(NetMsg.Wave, w.Build());
        }

        public static WaveState DecWave(byte[] payload)
        {
            NetReader r = new NetReader(payload);
            var wave = new WaveState { Id = r.Text() };
            int count = r.U16();
            for (int i = 0; i < count; i++)
            {
                wave.Groups.Add(new WaveGroup
                {
                    HostGroupId = r.Text(),
                    Draft = r.Text(),
                    X = NetFixed.ToMeters(r.I32()),
                    Z = NetFixed.ToMeters(r.I32()),
                    Members = r.U16(),
                    TargetOwner = NetPeerRegistry.OwnerAtSlot(r.Var()), Virtual = r.Bool()
                });
            }
            if (r.HasMore()) wave.Partial = r.Bool();
            if (wave.Partial && r.HasMore())
            {
                int retired = r.U16();
                if (retired > 4096) throw new InvalidOperationException("too many retired wave groups");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < retired; i++)
                {
                    string id = r.Text();
                    if (string.IsNullOrEmpty(id) || id.Length > 256 || !seen.Add(id))
                        throw new InvalidOperationException("invalid retired wave group");
                    wave.Retired.Add(id);
                }
            }
            if (r.HasMore()) throw new InvalidOperationException("unexpected wave data");
            return wave;
        }

        public static NetMessage EncGroups(List<GroupState> groups)
        {
            NetWriter w = new NetWriter();
            int count = groups == null ? 0 : groups.Count;
            w.U16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                GroupState g = groups[i];
                w.Text(g.Id ?? "").Text(g.Draft ?? "")
                 .I32(NetFixed.FromMeters(g.X)).I32(NetFixed.FromMeters(g.Z))
                 .U16((ushort)Math.Max(0, g.Members))
                 .I32(g.Handle)
                 .Var(NetPeerRegistry.SlotOf(g.Owner));
                string[] people = g.CharacterIds ?? new string[0];
                w.U16((ushort)people.Length);
                foreach (string id in people) w.Text(id);
            }
            // A tail preserves the existing protocol-7 group records for older readers.
            int names = 0;
            if (groups != null) foreach (GroupState group in groups)
                if (!string.IsNullOrEmpty(group.Owner) && !string.IsNullOrEmpty(group.Name)) names++;
            if (names > 0)
            {
                w.I32(0x4E414D45).U8(1).U16((ushort)names);
                foreach (GroupState group in groups)
                    if (!string.IsNullOrEmpty(group.Owner) && !string.IsNullOrEmpty(group.Name))
                        w.Text(group.Id).Text(group.Name);
            }
            return new NetMessage(NetMsg.Groups, w.Build());
        }

        public static List<GroupState> DecGroups(byte[] payload)
        {
            return DecGroups(payload, false);
        }

        internal static List<GroupState> DecGroups(byte[] payload, bool fast)
        {
            var list = new List<GroupState>();
            HashSet<GroupState> unresolved = null;
            NetReader r = new NetReader(payload);
            int count = r.U16();
            for (int i = 0; i < count; i++)
            {
                var group = new GroupState
                {
                    Id = r.Text(),
                    Draft = r.Text(),
                    X = NetFixed.ToMeters(r.I32()),
                    Z = NetFixed.ToMeters(r.I32()),
                    Members = r.U16(),
                    Handle = r.I32()
                };
                uint slot = r.Var();
                group.Owner = NetPeerRegistry.OwnerAtSlot(slot);
                // A fast projection can overtake the reliable roster and first
                // definition. Only slot zero denotes an actual unowned group.
                if (fast && slot != 0 && group.Owner == null)
                {
                    if (unresolved == null) unresolved = new HashSet<GroupState>();
                    unresolved.Add(group);
                }
                int people = r.U16();
                if (people > 4096 || people > group.Members) throw new InvalidOperationException("invalid group membership");
                group.CharacterIds = new string[people];
                for (int p = 0; p < people; p++) group.CharacterIds[p] = r.Text();
                list.Add(group);
            }
            if (r.HasMore())
            {
                if (r.I32() != 0x4E414D45 || r.U8() != 1) throw new InvalidOperationException("invalid squad name extension");
                int names = r.U16();
                if (names > list.Count) throw new InvalidOperationException("invalid squad name count");
                var indexed = new Dictionary<string, GroupState>(StringComparer.Ordinal);
                foreach (GroupState group in list) indexed.Add(group.Id, group);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < names; i++)
                {
                    string id = r.Text(), name = r.Text();
                    GroupState group;
                    if (!indexed.TryGetValue(id, out group) || !seen.Add(id)
                        || (string.IsNullOrEmpty(group.Owner) && (unresolved == null || !unresolved.Contains(group)))
                        || !NetGroups.ValidName(name))
                        throw new InvalidOperationException("invalid squad name");
                    group.Name = name;
                }
                if (r.HasMore()) throw new InvalidOperationException("unexpected squad name data");
            }
            if (unresolved != null) list.RemoveAll(unresolved.Contains);
            return list;
        }

        /// <summary>Seats plus the peace table: everything a guest needs to name and place
        /// the other players. Sent on join and whenever either part changes.</summary>
        public sealed class RoomState
        {
            public readonly List<NetPeer> Seats = new List<NetPeer>();
            public readonly List<string> Pacts = new List<string>();
            public readonly List<NetBases.SaveData> Bases = new List<NetBases.SaveData>();
            public bool HasBases;
            public readonly Dictionary<string, string> Structures = new Dictionary<string, string>();
            public bool HasStructures;
            public readonly List<string> Alliances = new List<string>();
            public readonly List<string> AllianceOffers = new List<string>();
            public bool HasAlliances;
        }

        public static NetMessage EncRoster(List<NetPeer> peers, List<string> pacts)
        { return EncRoster(peers, pacts, NetBases.Export(), NetCoop.ExportStructureOwners(),
            NetPact.ExportAlliances(), NetPact.ExportAllianceOffers()); }

        public static NetMessage EncRoster(RoomState state)
        { return EncRoster(state.Seats, state.Pacts, state.Bases, state.Structures, state.Alliances, state.AllianceOffers); }

        private static NetMessage EncRoster(List<NetPeer> peers, List<string> pacts,
            List<NetBases.SaveData> bases, Dictionary<string, string> structures,
            List<string> alliances, List<string> offers)
        {
            NetWriter w = new NetWriter();
            int count = peers == null ? 0 : peers.Count;
            if (count > NetPeerRegistry.MaxHistoricalPeers) throw new InvalidOperationException("player history limit exceeded");
            w.Var((uint)count);
            for (int i = 0; i < count; i++)
            {
                NetPeer p = peers[i];
                if (p == null) { w.Text("").Text("").Bool(false); continue; }
                w.Text(p.Owner ?? "").Text(p.Name ?? "").Bool(p.Active);
            }
            int pairs = pacts == null ? 0 : Math.Min(4096, pacts.Count);
            w.U16((ushort)pairs);
            for (int i = 0; i < pairs; i++) w.Text(pacts[i] ?? "");
            // Keep the reserved identity slots aligned with the following base block.
            // Public rosters need owner/name only; recovery metadata remains host-side.
            for (int i = 0; i < count; i++)
            {
                w.Text("");
            }
            bases = bases ?? new List<NetBases.SaveData>();
            w.U16((ushort)bases.Count);
            for (int i = 0; i < bases.Count; i++)
            {
                NetBases.SaveData b = bases[i];
                w.Text(b.Key).Text(b.Owner).F32(b.X).F32(b.Z).Bool(b.Alive).I32(b.FallenDay)
                 .F32(b.Partial).Bool(b.Horizontal).F32(b.Length).F32(b.Rotation);
            }
            structures = structures ?? new Dictionary<string, string>(StringComparer.Ordinal);
            w.I32(structures.Count);
            foreach (var entry in structures) w.Text(entry.Key).Text(entry.Value);
            alliances = alliances ?? new List<string>();
            w.U16((ushort)Math.Min(4096, alliances.Count));
            for (int i = 0; i < alliances.Count && i < 4096; i++) w.Text(alliances[i] ?? "");
            offers = offers ?? new List<string>();
            w.U16((ushort)Math.Min(4096, offers.Count));
            for (int i = 0; i < offers.Count && i < 4096; i++) w.Text(offers[i] ?? "");
            return new NetMessage(NetMsg.Roster, w.Build());
        }

        public static RoomState DecRoster(byte[] payload)
        {
            var state = new RoomState();
            NetReader r = new NetReader(payload);
            // Read every wire entry first, so the optional identity tail stays aligned
            // even when an entry is later dropped for having no owner.
            List<NetPeer> wire = new List<NetPeer>();
            uint count = r.Var();
            if (count > NetPeerRegistry.MaxHistoricalPeers) throw new InvalidOperationException("invalid player history");
            for (int i = 0; i < count && r.HasMore(); i++)
            {
                wire.Add(new NetPeer
                {
                    Owner = r.Text(),
                    Name = r.Text(),
                    Active = r.Bool()
                });
            }
            try
            {
                int pairs = r.U16();
                for (int i = 0; i < pairs && r.HasMore(); i++) state.Pacts.Add(r.Text());
            }
            catch (Exception) { }   // a build that predates pacts in the roster
            // Identity tail (optional: a build that predates it sends nothing).
            for (int i = 0; i < wire.Count && r.HasMore(); i++)
            {
                try { wire[i].Key = r.Text(); } catch (Exception) { break; }
            }
            for (int i = 0; i < wire.Count; i++)
                if (!string.IsNullOrEmpty(wire[i].Owner)) state.Seats.Add(wire[i]);
            if (r.HasMore())
            {
                int bases = r.U16();
                if (bases > 4096) throw new InvalidOperationException("invalid base roster");
                for (int i = 0; i < bases; i++)
                {
                    var saved = new NetBases.SaveData
                    {
                        Key = r.Text(), Owner = r.Text(), X = r.F32(), Z = r.F32(),
                        Alive = r.Bool(), FallenDay = r.I32(), Partial = r.F32(), Horizontal = r.Bool(),
                        Length = r.F32(), Rotation = r.F32()
                    };
                    // Positions feed distance checks and the mirror geometry reaches the
                    // native adapter; a malformed roster must not carry NaN into either.
                    if (float.IsNaN(saved.X) || float.IsInfinity(saved.X)
                        || float.IsNaN(saved.Z) || float.IsInfinity(saved.Z)
                        || !NetBasesPatches.ValidGeometry(saved.Length, saved.Rotation))
                        throw new InvalidOperationException("invalid base geometry");
                    state.Bases.Add(saved);
                }
                state.HasBases = true;
            }
            if (r.HasMore())
            {
                int countStructures = r.I32();
                if (countStructures < 0 || countStructures > 16384)
                    throw new InvalidOperationException("invalid structure roster");
                for (int i = 0; i < countStructures; i++)
                {
                    string key = r.Text(), owner = r.Text();
                    if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(owner)) state.Structures[key] = owner;
                }
                state.HasStructures = true;
            }
            if (r.HasMore())
            {
                int countAlliances = r.U16();
                if (countAlliances > 4096) throw new InvalidOperationException("invalid alliance roster");
                for (int i = 0; i < countAlliances; i++) state.Alliances.Add(r.Text());
                int countOffers = r.U16();
                if (countOffers > 4096) throw new InvalidOperationException("invalid alliance offer roster");
                for (int i = 0; i < countOffers; i++) state.AllianceOffers.Add(r.Text());
                state.HasAlliances = true;
            }
            return state;
        }

        public static NetMessage EncUnits(List<UnitState> units)
        {
            NetWriter w = new NetWriter();
            int count = units == null ? 0 : units.Count;
            w.U16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                UnitState u = units[i];
                w.Text(u.Id ?? "")
                 .I32(NetFixed.FromMeters(u.X)).I32(NetFixed.FromMeters(u.Z))
                 .Var(NetPeerRegistry.SlotOf(u.Owner)).Bool(u.Soldier).Text(u.Info ?? "");
            }
            return new NetMessage(NetMsg.Units, w.Build());
        }

        public static List<UnitState> DecUnits(byte[] payload)
        { return ReadUnits(new NetReader(payload)); }

        internal static List<UnitState> ReadUnits(NetReader r)
        {
            var list = new List<UnitState>();
            int count = r.U16();
            for (int i = 0; i < count; i++)
            {
                list.Add(new UnitState
                {
                    Id = r.Text(),
                    X = NetFixed.ToMeters(r.I32()),
                    Z = NetFixed.ToMeters(r.I32()),
                    Owner = NetPeerRegistry.OwnerAtSlot(r.Var()), Soldier = r.Bool(), Info = r.Text()
                });
            }
            return list;
        }

        public static NetMessage EncCombat(List<CombatState> states)
        {
            NetWriter w = new NetWriter();
            int count = states == null ? 0 : states.Count;
            w.U16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                CombatState s = states[i];
                byte flags = (byte)((s.Dead ? 1 : 0) | (s.NativeDeath ? 2 : 0));
                w.Text(s.Id ?? "").U8((byte)Math.Round(Math.Max(0f, Math.Min(1f, s.Hp01)) * 255f))
                 .U8(flags);
            }
            return new NetMessage(NetMsg.Combat, w.Build());
        }

        public static List<CombatState> DecCombat(byte[] payload)
        {
            var list = new List<CombatState>();
            NetReader r = new NetReader(payload);
            int count = r.U16();
            for (int i = 0; i < count; i++)
            {
                string id = r.Text();
                float hp = r.U8() / 255f;
                byte flags = r.U8();
                list.Add(new CombatState
                {
                    Id = id,
                    Hp01 = hp,
                    Dead = (flags & 1) != 0,
                    NativeDeath = (flags & 2) != 0
                });
            }
            return list;
        }

        public static NetMessage EncBuildings(List<BuildingOp> ops)
        {
            NetWriter w = new NetWriter();
            int count = ops == null ? 0 : ops.Count;
            w.U16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                BuildingOp op = ops[i];
                w.U8(op.Op).Text(op.Key ?? "");
                if (op.Op == BuildingOp.OpCreate)
                {
                    w.Text(op.DraftId ?? "")
                     .I32(NetFixed.FromMeters(op.X)).I32(NetFixed.FromMeters(op.Z))
                     .U16(ProgressUnits(op.Progress)).Bool(op.Done);
                }
                else if (op.Op == BuildingOp.OpProgress)
                {
                    w.U16(ProgressUnits(op.Progress));
                }
                else if (op.Op == BuildingOp.OpAdopted)
                {
                    w.Text(op.DraftId ?? "").F32(op.Partial).Bool(op.Horizontal).F32(op.Length).F32(op.Rotation);
                }
            }
            // Keep the original operation bodies readable by older peers. Geometry
            // follows as a keyed extension so mixed operation batches stay aligned.
            int creates = 0;
            for (int i = 0; i < count; i++) if (ops[i].Op == BuildingOp.OpCreate) creates++;
            w.U16((ushort)creates);
            for (int i = 0; i < count; i++)
                if (ops[i].Op == BuildingOp.OpCreate)
                    w.Text(ops[i].Key ?? "").F32(ops[i].Rotation).F32(ops[i].ScaleX);
            return new NetMessage(NetMsg.Buildings, w.Build());
        }

        public static List<BuildingOp> DecBuildings(byte[] payload)
        {
            var ops = new List<BuildingOp>();
            NetReader r = new NetReader(payload);
            int count = r.U16();
            for (int i = 0; i < count; i++)
            {
                BuildingOp op = new BuildingOp();
                op.Op = r.U8();
                op.Key = r.Text();
                if (op.Op > BuildingOp.OpAdopted || string.IsNullOrEmpty(op.Key))
                    throw new InvalidOperationException("invalid building operation");
                if (op.Op == BuildingOp.OpCreate)
                {
                    op.DraftId = r.Text();
                    op.X = NetFixed.ToMeters(r.I32());
                    op.Z = NetFixed.ToMeters(r.I32());
                    op.Progress = r.U16() / 1000f;
                    op.Done = r.Bool();
                }
                else if (op.Op == BuildingOp.OpProgress)
                {
                    op.Progress = r.U16() / 1000f;
                }
                else if (op.Op == BuildingOp.OpAdopted)
                {
                    op.DraftId = r.Text();
                    op.Partial = r.F32(); op.Horizontal = r.Bool(); op.Length = r.F32(); op.Rotation = r.F32();
                    if (float.IsNaN(op.Partial) || float.IsInfinity(op.Partial) || op.Partial <= 0f
                        || op.Partial > 1f || !NetBasesPatches.ValidGeometry(op.Length, op.Rotation))
                        throw new InvalidOperationException("invalid building geometry");
                }
                if (op.Progress > 1f) throw new InvalidOperationException("invalid building progress");
                ops.Add(op);
            }
            if (r.HasMore())
            {
                int geometryCount = r.U16();
                var creates = new Dictionary<string, BuildingOp>(StringComparer.Ordinal);
                for (int i = 0; i < ops.Count; i++)
                    if (ops[i].Op == BuildingOp.OpCreate) creates.Add(ops[i].Key, ops[i]);
                if (geometryCount > creates.Count)
                    throw new InvalidOperationException("invalid building geometry count");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < geometryCount; i++)
                {
                    string key = r.Text();
                    float rotation = r.F32(), scaleX = r.F32();
                    BuildingOp create;
                    if (!creates.TryGetValue(key, out create) || !seen.Add(key)
                        || !NetSync.ValidPlacement(rotation, scaleX))
                        throw new InvalidOperationException("invalid building placement geometry");
                    create.Rotation = rotation; create.ScaleX = scaleX;
                }
                if (r.HasMore()) throw new InvalidOperationException("unexpected building data");
            }
            return ops;
        }

        private static ushort ProgressUnits(float progress)
        {
            if (progress <= 0f) return 0;
            if (progress >= 1f) return 1000;
            return (ushort)Math.Round(progress * 1000f);
        }

        /// <summary>Host -> guest heartbeat: this guest's HQ, purse and room status.</summary>
        public sealed class SlowState
        {
            public float HqX, HqZ, Tide;
            public bool Truce;
            public int Food, Ammo, Wood, Fuel, Drugs;
            public Dictionary<string, float> Resources;
            public string TradeLine, WarLine, SiegeLine;
            public int Day, Hour;
            public float Speed;
            // The shared room order. Guests need it to show progress and to know how
            // much is still missing before they press 捐.
            public int ObjId;
            public string ObjResource = "";
            public float ObjGoal, ObjPool;
            public int ObjStart, ObjEnd, ObjDone;
        }

        public static NetMessage EncSlowState(SlowState s)
        {
            if (s == null) s = new SlowState();
            var writer = new NetWriter()
                .I32(NetFixed.FromMeters(s.HqX)).I32(NetFixed.FromMeters(s.HqZ))
                .F32(s.Tide).Bool(s.Truce)
                .I32(s.Food).I32(s.Ammo).I32(s.Wood).I32(s.Fuel).I32(s.Drugs)
                .I32(s.Day).I32(s.Hour).F32(s.Speed)
                .I32(s.ObjId).Text(s.ObjResource ?? "").F32(s.ObjGoal).F32(s.ObjPool)
                .I32(s.ObjStart).I32(s.ObjEnd).I32(s.ObjDone);
            if (s.Resources != null)
            {
                if (s.Resources.Count > 512) throw new InvalidOperationException("Resource snapshot too large");
                writer.Var((uint)s.Resources.Count);
                foreach (KeyValuePair<string, float> item in s.Resources)
                {
                    ValidateResource(item.Key, item.Value);
                    writer.Text(item.Key).F32(item.Value);
                }
                if (s.TradeLine != null || s.WarLine != null || s.SiegeLine != null)
                {
                    ValidateStatus(s.TradeLine); ValidateStatus(s.WarLine); ValidateStatus(s.SiegeLine);
                    writer.Text(s.TradeLine ?? "").Text(s.WarLine ?? "").Text(s.SiegeLine ?? "");
                }
            }
            return new NetMessage(NetMsg.SlowState, writer.Build());
        }

        public static SlowState DecSlowState(byte[] payload)
        {
            NetReader r = new NetReader(payload);
            var s = new SlowState();
            s.HqX = NetFixed.ToMeters(r.I32());
            s.HqZ = NetFixed.ToMeters(r.I32());
            s.Tide = r.F32();
            s.Truce = r.Bool();
            s.Food = r.I32();
            s.Ammo = r.I32();
            s.Wood = r.I32();
            s.Fuel = r.I32();
            s.Drugs = r.I32();
            s.Day = r.I32();
            s.Hour = r.I32();
            s.Speed = r.F32();
            // Tail added with the shared order; an older host simply has nothing left.
            if (r.HasMore())
            {
                s.ObjId = r.I32(); s.ObjResource = r.Text();
                s.ObjGoal = r.F32(); s.ObjPool = r.F32();
                s.ObjStart = r.I32(); s.ObjEnd = r.I32(); s.ObjDone = r.I32();
            }
            if (r.HasMore())
            {
                uint count = r.Var();
                if (count > 512) throw new InvalidOperationException("Resource snapshot too large");
                s.Resources = new Dictionary<string, float>(StringComparer.Ordinal);
                for (uint i = 0; i < count; i++)
                {
                    string id = r.Text(); float amount = r.F32();
                    ValidateResource(id, amount);
                    s.Resources.Add(id, amount);
                }
                if (r.HasMore())
                {
                    s.TradeLine = r.Text(); s.WarLine = r.Text(); s.SiegeLine = r.Text();
                    ValidateStatus(s.TradeLine); ValidateStatus(s.WarLine); ValidateStatus(s.SiegeLine);
                }
                if (r.HasMore()) throw new InvalidOperationException("Unexpected resource snapshot tail");
            }
            return s;
        }

        private static void ValidateResource(string id, float amount)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128
                || float.IsNaN(amount) || float.IsInfinity(amount) || amount < 0f)
                throw new InvalidOperationException("Invalid resource snapshot entry");
        }

        private static void ValidateStatus(string text)
        {
            if (text != null && text.Length > 2048) throw new InvalidOperationException("Room status too large");
        }

        /// <summary>
        /// Pure change test for the slow heartbeat. The guest only needs the purse,
        /// clock, pact and shared order; if all of those are the same as last time,
        /// sending the packet again is pure waste. Epsilon keeps a jittering float
        /// from turning into a once-per-poll stream.
        /// </summary>
        public static bool SlowStateChanged(SlowState a, SlowState b)
        {
            if (a == null || b == null) return true;
            if (a.TradeLine != b.TradeLine || a.WarLine != b.WarLine || a.SiegeLine != b.SiegeLine) return true;
            if ((a.Resources == null) != (b.Resources == null)) return true;
            if (a.Resources != null)
            {
                if (a.Resources.Count != b.Resources.Count) return true;
                foreach (KeyValuePair<string, float> item in a.Resources)
                    if (!b.Resources.TryGetValue(item.Key, out float value) || Math.Abs(value - item.Value) > 0.0001f)
                        return true;
            }
            if (a.Food != b.Food || a.Ammo != b.Ammo || a.Wood != b.Wood
                || a.Fuel != b.Fuel || a.Drugs != b.Drugs) return true;
            if (a.Day != b.Day || a.Hour != b.Hour) return true;
            if (Math.Abs(a.Speed - b.Speed) > 0.001f) return true;
            if (a.Truce != b.Truce) return true;
            if (Math.Abs(a.Tide - b.Tide) > 0.001f) return true;
            if (Math.Abs(a.HqX - b.HqX) > 0.2f || Math.Abs(a.HqZ - b.HqZ) > 0.2f) return true;
            if (a.ObjId != b.ObjId || a.ObjDone != b.ObjDone
                || a.ObjStart != b.ObjStart || a.ObjEnd != b.ObjEnd) return true;
            if (Math.Abs(a.ObjGoal - b.ObjGoal) > 0.01f
                || Math.Abs(a.ObjPool - b.ObjPool) > 0.01f) return true;
            return !string.Equals(a.ObjResource, b.ObjResource, StringComparison.Ordinal);
        }

        public static NetMessage EncResult(ushort cmdId, bool ok, string detail, string buildingKey = null)
        {
            var writer = new NetWriter().U16(cmdId).Bool(ok).Text(detail ?? "");
            if (buildingKey != null) writer.Text(buildingKey);
            return new NetMessage(NetMsg.CmdResult, writer.Build());
        }

        // -------------------------------------------------- host execution

        /// <summary>
        /// Everything the executor needs from the living world. The game wires
        /// reflection-backed implementations; tests wire fakes. Keeping this as
        /// data makes the dispatch loop fully testable offline.
        /// </summary>
        public sealed class Env
        {
            public Func<string, bool> CanInspectPerson;
            public Func<byte, object, string> GameplayAction;
            public Func<byte, object, Vector3, string> GameplayPlacement;
            /// <summary>Granted only by the local host entry point, never by a command payload.</summary>
            public bool HostAuthority;
            /// <summary>Group handle -> live group instance (null if gone).</summary>
            public Func<int, object> ResolveGroup;
            /// <summary>Player HQ structure instance (null outside a run).</summary>
            public Func<object> ResolvePlayerHq;
            /// <summary>Nearest player-owned structure to a world point (null if none).</summary>
            public Func<float, float, object> ResolveStructureNear;
            /// <summary>Native targeting: group.SetTarget(target, temporary, interruptable).</summary>
            public Action<object, object, bool, bool> OrderTarget;
            /// <summary>Native stand-down: clear the group's current target.</summary>
            public Action<object> ClearTarget;
            /// <summary>Horde pressure multiplier; lands behind the verified aggro consumer.</summary>
            public Action<float> SetTide;
            /// <summary>Truce/backstab switch over the affiliation tables.</summary>
            public Action<bool> SetPact;
            /// <summary>Current truce state, for pact idempotence checks.</summary>
            public Func<bool> GetTruce;
            /// <summary>B-colony world bridge: ledger, sites, squads (NetCoop).</summary>
            public CoopEnv Coop;
            /// <summary>Native replacement walking order for legacy callers.</summary>
            public Action<object, float, float> OrderMoveGroup;
            public Func<object, NetOrders.GroundMove, string> GroundMove;
            /// <summary>Claim a building as a coop HQ by world point. Returns null on success.</summary>
            public Func<float, float, string, float, string> ClaimBase;
            public Func<string, float, float, string, float, bool, string> ClaimSelected;
            public Func<string, float, float, string, float, bool, float, float, string> ClaimGeometry;
            public Func<byte, string> SetTimeSpeed;
            public Func<NetOrders.Intent, string> SquadIntent;
            public Func<string, string, string, float, string> LootDiscard;
            /// <summary>Queue a native squad training at the barracks near a point.</summary>
            public Func<float, float, string, int, int, int[], string> Recruit;
            /// <summary>Same, with the training flag (1/0, or -1 when the guest did not send it).</summary>
            public Func<float, float, string, int, int, int[], int, string> RecruitEx;
        }

        /// <summary>
        /// Decode + execute one command. Returns the result message for the
        /// wire; never throws - failures become CmdResult(ok=false).
        /// </summary>
        /// <summary>
        /// The playable map is a couple of kilometres across. A coordinate beyond this is
        /// not a long walk, it is a malformed or hostile order, and clamping it keeps the
        /// host from pathing a squad into NaN space.
        /// </summary>
        public const float MaxWorldMeters = 4000f;

        public static float ClampWorld(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
            if (v < -MaxWorldMeters) return -MaxWorldMeters;
            if (v > MaxWorldMeters) return MaxWorldMeters;
            return v;
        }

        public static float ClampAmount(float v, float max)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 0f;
            return v > max ? max : v;
        }

        /// <summary>
        /// Unattributed groups must not become everybody's troops. Native host squads
        /// are attributed while collecting them; remote commands never infer ownership.
        /// </summary>
        private static string NotMine(int handle)
        {
            string owner = NetCoop.OwnerOfSquad(handle);
            if (owner == null) return "这支小队的归属尚未同步，暂时不能操作";
            string seat = NetCoop.CurrentOwner;
            if (seat == null) return "没有有效的玩家身份";
            return string.Equals(owner, seat, StringComparison.Ordinal) ? null : "那是别人的小队";
        }

        public static NetMessage Execute(NetMessage cmd, Env env)
        {
            NetReader r = new NetReader(cmd.Payload);
            ushort id = r.U16();
            byte type = r.U8();
            // Compile only the required handler group on first use. Keep one reader,
            // one exception boundary and the original seat context for the whole order.
            try
            {
                switch (type)
                {
                    case Contribute: case OfferAlliance: case AcceptAlliance: case LeaveAlliance:
                    case RecallConvoy: case Trade: case TradeDecision: case TruceSeat:
                        return Relations();
                    case SquadRecruit: case ClaimBase: case Build: case Gift: case SquadCreate:
                        return BaseOrders();
                    case Adopt: case PartialAdapt: return Adoption();
                    case SquadMove: return Move();
                    case SquadAttack: return Attack();
                    case SquadIntent: case TimeSpeed: case Raid: case Strike: case Tide: case Pact:
                    case Recall:
                        return FieldOrders();
                    default:
                        return CityOrders();
                }
            }
            catch (Exception e)
            {
                return EncResult(id, false, e.Message);
            }

            NetMessage CityOrders()
            {
                switch (type)
                {
                    case InspectPerson:
                        {
                            string person = r.Text();
                            if (string.IsNullOrEmpty(person) || person.Length > 128 || r.HasMore())
                                return EncResult(id, false, "人物身份无效。");
                            bool allowed = env.CanInspectPerson != null && env.CanInspectPerson(person);
                            return EncResult(id, allowed, allowed ? "人物状态已发送。" : "只能查看自己基地里仍在的居民。");
                        }
                    case LootDiscard:
                        {
                            string target = r.Text(), person = r.Text(), resource = r.Text();
                            float amount = r.F32();
                            if (target.Length > 256 || person.Length > 128 || resource.Length == 0 || resource.Length > 128
                                || target.Length == 0 && person.Length == 0 || r.HasMore()
                                || float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f || amount > 10000f)
                                return EncResult(id, false, "无效的丢弃请求");
                            if (env.LootDiscard == null) return EncResult(id, false, "丢弃通道尚未就绪");
                            string refusal = env.LootDiscard(target, person, resource, amount);
                            return EncResult(id, refusal == null, refusal ?? "丢弃已同步。");
                        }
                    case GameplayAction:
                        {
                            byte action = r.U8(); int handle = r.I32();
                            if (action > 2 || (action == 2 ? handle != 0 : handle <= 0) || r.HasMore())
                                return EncResult(id, false, "无效的基地操作。");
                            object target = null;
                            if (action != 2)
                            {
                                string wrong = NotMine(handle);
                                if (wrong != null) return EncResult(id, false, wrong);
                                target = GroupOrThrow(env, handle);
                            }
                            if (env.GameplayAction == null) return EncResult(id, false, "玩法操作通道尚未就绪。");
                            string refusal = env.GameplayAction(action, target);
                            return EncResult(id, refusal == null, refusal ?? GameplayPresentation.LastActionResult ?? "操作已完成。");
                        }
                    case GameplayPlacement:
                        {
                            byte action = r.U8(); int handle = r.I32();
                            Vector3 position = new Vector3(NetFixed.ToMeters(r.I32()),
                                NetFixed.ToMeters(r.I32()), NetFixed.ToMeters(r.I32()));
                            if (action > 2 || handle <= 0 || r.HasMore())
                                return EncResult(id, false, "无效的地图放置命令。");
                            if (action != 2 && !GameplayPlacementMap.Contains(position))
                                return EncResult(id, false, "放置位置超出地图范围。");
                            string wrong = NotMine(handle);
                            if (wrong != null) return EncResult(id, false, wrong);
                            object target = GroupOrThrow(env, handle);
                            if (env.GameplayPlacement == null)
                                return EncResult(id, false, "地图放置通道尚未就绪。");
                            string refusal = env.GameplayPlacement(action, target, position);
                            return EncResult(id, refusal == null,
                                refusal ?? GameplayPresentation.LastActionResult ?? "放置已完成。");
                        }
                    case AreaWorkIntent:
                        {
                            string refusal = NetAreaWorks.ExecutePayload(cmd.Payload);
                            return EncResult(id, refusal == null, refusal ?? "区域任务已确认。");
                        }
                    case VehicleIntent:
                        return NetVehicleRepairs.ExecuteCommand(cmd);
                    case ConstructionIntent:
                        {
                            string refusal = NetConstructionOrders.ExecutePayload(cmd.Payload);
                            return EncResult(id, refusal == null, refusal ?? "施工操作已确认。");
                        }
                    case PowerIntent:
                        return NetPower.ExecuteCommand(cmd);
                    case WorkIntent:
                        {
                            var intent = new NetWorkOrders.Intent { Key = r.Text(), Slot = r.Text(), Generation = r.I32(),
                                Kind = r.U8(), Amount = r.I32(), All = r.Bool() };
                            if (r.HasMore()) return EncResult(id, false, "无效的劳工安排");
                            string refusal = NetWorkOrders.Execute(intent);
                            return EncResult(id, refusal == null, refusal ?? "劳工安排已确认。");
                        }
                    case SquadRename:
                        {
                            int handle = r.I32(); string name = r.Text();
                            if (r.HasMore() || !NetGroups.ValidName(name))
                                return EncResult(id, false, "小队名称为空、过长或含控制字符");
                            string wrong = NotMine(handle);
                            if (wrong != null) return EncResult(id, false, wrong);
                            return NetGroups.SetName(GroupOrThrow(env, handle), name)
                                ? EncResult(id, true, "小队名称已更新")
                                : EncResult(id, false, "小队改名接口尚未就绪");
                        }
                    case FactionDecision:
                        {
                            byte faction = r.U8(); int issuedDay = r.I32(); byte choice = r.U8();
                            if (faction < 1 || faction > 3 || issuedDay < 0 || choice > 2 || r.HasMore())
                                return EncResult(id, false, "这项居民诉求已无法答复。");
                            string refusal = FactionPatches.ResolveRemote(NetCoop.CurrentOwner, (Faction)faction, issuedDay, choice);
                            return EncResult(id, refusal == null, refusal ?? "已答复居民诉求。");
                        }
                    case StructureIntent:
                        {
                            var intent = new NetStructureOrders.Intent { Kind = r.U8(), Key = r.Text(), Recipe = r.Text(), All = r.Bool() };
                            if (r.HasMore()) return EncResult(id, false, "无效的建筑操作");
                            string refusal = NetStructureOrders.Execute(intent);
                            return EncResult(id, refusal == null, refusal ?? "structure operation accepted");
                        }
                    default: return EncResult(id, false, "unknown command " + type);
                }
            }

            NetMessage FieldOrders()
            {
                switch (type)
                {
                    case SquadIntent:
                        {
                            var intent = new NetOrders.Intent { Kind = r.U8(), Handle = r.I32(),
                                TargetHandle = r.I32(), StructureKey = r.Text(),
                    X = ClampWorld(NetFixed.ToMeters(r.I32())), Y = r.F32(),
                    Z = ClampWorld(NetFixed.ToMeters(r.I32())), Radius = r.F32(), Weapon = r.Text(),
                                Queued = r.Bool() };
                            string wrong = NotMine(intent.Handle);
                            if (wrong != null) return EncResult(id, false, wrong);
                if (intent.Kind < NetOrders.Enter || intent.Kind > NetOrders.AttackOnGround
                    || intent.StructureKey.Length > 512 || intent.Weapon.Length > 128
                    || float.IsNaN(intent.Y) || float.IsInfinity(intent.Y)
                    || float.IsNaN(intent.Radius) || float.IsInfinity(intent.Radius)
                    || intent.Radius < 0f || intent.Radius > 10000f)
                                return EncResult(id, false, "无效的小队指令");
                            if (env.SquadIntent == null) return EncResult(id, false, "小队操作通道未就绪");
                            string refusal = env.SquadIntent(intent);
                            return EncResult(id, refusal == null, refusal ?? "squad order accepted");
                        }
                    case TimeSpeed:
                        {
                            byte speed = r.U8();
                            if (speed > 3) return EncResult(id, false, "无效的时间速度");
                            if (env.SetTimeSpeed == null) return EncResult(id, false, "时间接口未就绪");
                            string refusal = env.SetTimeSpeed(speed);
                            return refusal == null ? EncResult(id, true, "shared time updated")
                                : EncResult(id, false, refusal);
                        }
                    case Raid:
                        {
                            int handle = r.I32();
                            string wrong = NotMine(handle);
                            if (wrong != null) return EncResult(id, false, wrong);
                            object group = GroupOrThrow(env, handle);
                            object hq = env.ResolvePlayerHq != null ? env.ResolvePlayerHq() : null;
                            if (hq == null) return EncResult(id, false, "no HQ standing");
                            env.OrderTarget(group, hq, false, true);
                            return EncResult(id, true, Name(Raid));
                        }
                    case Strike:
                        {
                            // Reserved verb with no player path and no host resolver.
                            // Answer explicitly instead of pretending the order failed for
                            // a local reason the player could act on.
                            return EncResult(id, false, "这个指令还没开放");
                        }
                    case Tide:
                        {
                            if (!env.HostAuthority) return EncResult(id, false, "只有房主能调整尸潮压力");
                            float mult = r.F32();
                            if (float.IsNaN(mult) || float.IsInfinity(mult) || mult < 0.5f || mult > 3f)
                                return EncResult(id, false, "尸潮压力须在0.5至3倍之间");
                            if (env.SetTide == null)
                                return EncResult(id, false, "尸潮压力控制器尚未就绪");
                            env.SetTide(mult);
                            return EncResult(id, true, Name(Tide));
                        }
                    case Pact:
                        {
                            if (!env.HostAuthority) return EncResult(id, false, "只有房主能修改全房停战规则");
                            bool truce = r.Bool();
                            if (env.GetTruce != null && env.GetTruce() == truce)
                                return EncResult(id, true, "already " + (truce ? "truce" : "hostile"));
                            if (env.SetPact != null) env.SetPact(truce);
                            return EncResult(id, true, truce ? "truce" : "backstab");
                        }
                    case Recall:
                        {
                            int handle = r.I32();
                            string wrong = NotMine(handle);
                            if (wrong != null) return EncResult(id, false, wrong);
                            object group = GroupOrThrow(env, handle);
                            if (env.ClearTarget != null) env.ClearTarget(group);
                            return EncResult(id, true, Name(Recall));
                        }
                    default: return EncResult(id, false, "unknown command " + type);
                }
            }

            NetMessage BaseOrders()
            {
                switch (type)
                {
                    case SquadRecruit:
                        {
                            float rx = ClampWorld(NetFixed.ToMeters(r.I32()));
                            float rz = ClampWorld(NetFixed.ToMeters(r.I32()));
                            r.Text();          // legacy owner field: the seat is authoritative
                            int weapon = r.I32();
                            int gear = r.I32();
                            int count = r.U8();
                            if (count > 32) count = 32;
                            int[] skills = count == 0 ? null : new int[count];
                            for (int i = 0; i < count; i++) skills[i] = r.I32();
                            // Trailing training flag (0.26.10 builds); absent from older guests.
                            int training = -1;
                            if (r.HasMore()) training = r.U8() != 0 ? 1 : 0;
                            if (env.Recruit == null && env.RecruitEx == null)
                                return EncResult(id, false, "招兵未就绪");
                            // Owned by the sender, never by whatever the payload claims.
                            string owner = NetCoop.CurrentOwner;
                            if (string.IsNullOrEmpty(owner)) return EncResult(id, false, "没有座位");
                            string refusal = env.RecruitEx != null
                                ? env.RecruitEx(rx, rz, owner, weapon, gear, skills, training)
                                : env.Recruit(rx, rz, owner, weapon, gear, skills);
                            return refusal == null
                                ? EncResult(id, true, "squad training queued")
                                : EncResult(id, false, refusal);
                        }
                    case ClaimBase:
                        {
                            float cx = ClampWorld(NetFixed.ToMeters(r.I32()));
                            float cz = ClampWorld(NetFixed.ToMeters(r.I32()));
                            r.Text();          // legacy owner field: the seat is authoritative
                            float partial = r.F32();
                            string key = r.HasMore() ? r.Text() : "";
                            bool horizontal = r.HasMore() && r.Bool();
                            float length = r.HasMore() ? r.F32() : 0f;
                            float rotation = r.HasMore() ? r.F32() : 0f;
                            if (float.IsNaN(partial) || float.IsInfinity(partial)
                                || partial <= 0f || partial > 1f)
                                return EncResult(id, false, "总部面积无效");
                            // The base belongs to whoever sent the order. Trusting the
                            // payload let one player claim a building in another's name.
                            string owner = NetCoop.CurrentOwner;
                            if (string.IsNullOrEmpty(owner)) return EncResult(id, false, "没有座位");
                            if (!NetBasesPatches.ValidGeometry(length, rotation)) return EncResult(id, false, "总部几何无效");
                            if (env.ClaimBase == null && env.ClaimSelected == null && env.ClaimGeometry == null)
                                return EncResult(id, false, "no claim channel");
                            string refusal = env.ClaimGeometry != null
                                ? env.ClaimGeometry(key, cx, cz, owner, partial, horizontal, length, rotation)
                                : env.ClaimSelected != null
                                ? env.ClaimSelected(key, cx, cz, owner, partial, horizontal)
                                : env.ClaimBase(cx, cz, owner, partial);
                            return refusal == null
                                ? EncResult(id, true, "base claimed")
                                : EncResult(id, false, refusal);
                        }
                    case Build:
                        {
                            string draftId = r.Text();
                            string kind = r.Text();
                            float x = ClampWorld(NetFixed.ToMeters(r.I32()));
                            float z = ClampWorld(NetFixed.ToMeters(r.I32()));
                            float rotation = 0f, scaleX = 1f;
                            if (r.HasMore()) { rotation = r.F32(); scaleX = r.F32(); }
                            if (!NetSync.ValidPlacement(rotation, scaleX))
                                return EncResult(id, false, "建筑方向或长度无效");
                            if (string.IsNullOrEmpty(draftId) || draftId.Length > 96)
                                return EncResult(id, false, "unknown building");
                            if (env.Coop == null) return EncResult(id, false, "colony offline");
                            string err = NetCoop.StartBuild(draftId, kind, x, z, 30f, 10f, 6f, rotation, scaleX);
                            string key = err == null && NetCoop.Jobs.Count > 0
                                ? NetCoop.Jobs[NetCoop.Jobs.Count - 1].StructureKey : null;
                            return err == null
                                ? EncResult(id, true, "construction started", key)
                                : EncResult(id, false, err);
                        }
                    case Gift:
                        {
                            string resource = r.Text();
                            float amount = r.F32();
                            bool toClient = r.Bool();
                            if (toClient && !env.HostAuthority)
                                return EncResult(id, false, "只能赠送自己拥有的物资");
                            if (float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f || amount > 500f)
                                return EncResult(id, false, "amount out of range");
                            // Only a real resource id may reach the ledger lookup; an
                            // arbitrary string used to travel straight into the dictionary.
                            if (string.IsNullOrEmpty(resource) || resource.Length > 64
                                || !resource.StartsWith("res_", StringComparison.Ordinal))
                                return EncResult(id, false, "unknown resource");
                            if (env.Coop == null) return EncResult(id, false, "colony offline");
                            bool ok = NetCoop.Gift(resource, amount, toClient);
                            return ok
                                ? EncResult(id, true, resource)
                                : EncResult(id, false, "not enough " + resource);
                        }
                    case SquadCreate:
                        {
                            // Disabled: this was GameConsoleCommandHandler.SpawnSquadAt, an
                            // unlocked-false console cheat that skipped workers, weapons and
                            // training time. Kept as a recognised kind so old clients get a
                            // clear answer instead of silence; use SquadRecruit instead.
                            return EncResult(id, false, "招小队已改为在兵营里训练（点兵营 → 创建小队）");
                        }
                    default: return EncResult(id, false, "unknown command " + type);
                }
            }

            NetMessage Move()
            {
                int handle = r.I32();
                float x = ClampWorld(NetFixed.ToMeters(r.I32()));
                float z = ClampWorld(NetFixed.ToMeters(r.I32()));
                var move = new NetOrders.GroundMove { Handle = handle, X = x, Z = z, MouseX = x, MouseZ = z };
                bool extended = r.HasMore();
                if (extended)
                {
                    move.Queued = r.Bool(); move.Offroad = r.Bool(); move.Y = r.F32();
                    move.MouseX = ClampWorld(NetFixed.ToMeters(r.I32())); move.MouseY = r.F32();
                    move.MouseZ = ClampWorld(NetFixed.ToMeters(r.I32()));
                    if (r.HasMore()) move.CheckLoop = r.Bool();
                    if (r.HasMore() || float.IsNaN(move.Y) || float.IsInfinity(move.Y)
                        || float.IsNaN(move.MouseY) || float.IsInfinity(move.MouseY)
                        || Math.Abs(move.Y) > MaxWorldMeters || Math.Abs(move.MouseY) > MaxWorldMeters)
                        return EncResult(id, false, "invalid move destination");
                }
                string wrong = NotMine(handle);
                if (wrong != null) return EncResult(id, false, wrong);
                object group = GroupOrThrow(env, handle);
                if (env.GroundMove != null)
                {
                    string refusal = env.GroundMove(group, move);
                    return EncResult(id, refusal == null, refusal ?? Name(SquadMove));
                }
                if (extended) return EncResult(id, false, "no native move bridge");
                if (env.OrderMoveGroup == null)
                    return EncResult(id, false, "no move bridge");
                env.OrderMoveGroup(group, x, z);
                return EncResult(id, true, Name(SquadMove));
            }

            NetMessage Adoption()
            {
                switch (type)
                {
                    case Adopt:
                        {
                            string draftId = r.Text();
                            float ax = NetFixed.ToMeters(r.I32());
                            float az = NetFixed.ToMeters(r.I32());
                            int adopted;
                            string refusal = NetAdopt.Start(draftId, ax, az, out adopted);
                            return refusal == null
                                ? EncResult(id, true, Name(Adopt))
                                : EncResult(id, false, refusal);
                        }
                    case PartialAdapt:
                        {
                            string draftId = r.Text();
                            string buildingId = r.Text();
                            bool horizontal = r.Bool();
                            float share = r.F32();
                            bool extra = r.Bool();
                            float length = r.HasMore() ? r.F32() : 0f;
                            float rotation = r.HasMore() ? r.F32() : 0f;
                            string refusal = NetAdopt.StartPartial(buildingId, draftId,
                                                                   horizontal, share, extra, length, rotation);
                            return refusal == null
                                ? EncResult(id, true, "partial adapt")
                                : EncResult(id, false, refusal);
                        }
                    default: return EncResult(id, false, "unknown command " + type);
                }
            }

            NetMessage Relations()
            {
                switch (type)
                {
                    case Contribute:
                        {
                            float amount = r.F32();
                            if (amount <= 0f || amount > 500f)
                                return EncResult(id, false, "数量超出范围");
                            string mine = NetCoop.CurrentOwner;
                            if (string.IsNullOrEmpty(mine)) return EncResult(id, false, "没有座位");
                            string refusal = NetObjective.Contribute(mine, amount);
                            return refusal == null
                                ? EncResult(id, true, "contributed")
                                : EncResult(id, false, refusal);
                        }
                    case OfferAlliance:
                    case AcceptAlliance:
                        {
                            string other = r.Text();
                            string mine = NetCoop.CurrentOwner;
                            if (string.IsNullOrEmpty(mine)) return EncResult(id, false, "no seat");
                            string refusal = type == OfferAlliance
                                ? NetPact.TryOfferAlliance(mine, other)
                                : NetPact.TryAcceptAlliance(mine, other);
                            return refusal == null
                                ? EncResult(id, true, type == OfferAlliance ? "alliance offered" : "alliance accepted")
                                : EncResult(id, false, refusal);
                        }
                    case LeaveAlliance:
                        {
                            string mine = NetCoop.CurrentOwner;
                            int removed = NetPact.LeaveAlliance(mine);
                            return EncResult(id, true, "alliance left " + removed);
                        }
                    case RecallConvoy:
                        {
                            string mine = NetCoop.CurrentOwner;
                            if (string.IsNullOrEmpty(mine)) return EncResult(id, false, "没有座位");
                            IReadOnlyList<NetTrade.Convoy> convoys = NetTrade.All;
                            for (int i = convoys.Count - 1; i >= 0; i--)
                            {
                                NetTrade.Convoy convoy = convoys[i];
                                if (convoy == null || convoy.State != 0
                                    || (convoy.Owner != mine && convoy.Target != mine)) continue;
                                return NetTrade.Cancel(mine, convoy.Id)
                                    ? EncResult(id, true, "convoy recalled")
                                    : EncResult(id, false, "车队暂时无法召回，请确认出发方总部和运输小队仍可用");
                            }
                            return EncResult(id, false, "没有可召回的在途车队");
                        }
                    case Trade:
                        {
                            string target = r.Text();
                            string give = r.Text();
                            float giveAmount = r.F32();
                            string want = r.Text();
                            float wantAmount = r.F32();
                            int escort = r.HasMore() ? r.I32() : 0;
                            if (r.HasMore()) return EncResult(id, false, "无效的贸易提案");
                            string mine = NetCoop.CurrentOwner;
                            if (string.IsNullOrEmpty(mine)) return EncResult(id, false, "没有座位");
                            // The sender pays, so the sender is the seat, never the payload.
                            string offerId;
                            string refusal = NetTradeConsent.Request(mine, target, give, giveAmount,
                                                               want, wantAmount, escort, out offerId);
                            return refusal == null
                                ? EncResult(id, true, "贸易提案已送达，等待对方接受")
                                : EncResult(id, false, refusal);
                        }
                    case TradeDecision:
                        {
                            string offerId = r.Text(); byte choice = r.U8(); Guid parsed;
                            if (!Guid.TryParseExact(offerId, "N", out parsed) || choice < 1 || choice > 3 || r.HasMore())
                                return EncResult(id, false, "无效的贸易答复");
                            string refusal = NetTradeConsent.Decide(NetCoop.CurrentOwner, offerId, (NetTradeConsent.Decision)choice);
                            return EncResult(id, refusal == null, refusal ?? "贸易答复已确认");
                        }
                    case TruceSeat:
                        {
                            string other = r.Text();
                            bool truce = r.Bool();
                            string mine = NetCoop.CurrentOwner;
                            if (string.IsNullOrEmpty(mine)) return EncResult(id, false, "没有座位");
                            if (string.IsNullOrEmpty(other) || other == mine)
                                return EncResult(id, false, "不能和自己定和战");
                            NetPeer target = NetPeerRegistry.Of(other);
                            if (target == null)
                                return EncResult(id, false, "没有这个玩家");
                            // An offline colony keeps its war state, so peace must remain available.
                            if (!truce && !target.Active)
                                return EncResult(id, false, "对方已离线，无法宣战。");
                            if (!truce && NetPact.AreAllied(mine, other))
                                return EncResult(id, false, "请先退出同盟，再向该玩家宣战");
                            bool changed = NetPact.SetTruce(mine, other, truce);
                            if (changed)
                                NetEvents.Emit(truce ? NetEvents.Peace : NetEvents.WarDeclared,
                                    mine, other, "");
                            return EncResult(id, true,
                                (truce ? "truce: " : "hostile: ") + other
                                + (changed ? "" : " (unchanged)"));
                        }
                    default: return EncResult(id, false, "unknown command " + type);
                }
            }

            NetMessage Attack()
            {
                int handle = r.I32();
                int targetHandle = r.I32();
                string wrong = NotMine(handle);
                if (wrong != null) return EncResult(id, false, wrong);
                object group = GroupOrThrow(env, handle);
                object target = GroupOrThrow(env, targetHandle);
                if (env.OrderTarget == null) return EncResult(id, false, "no targeting");
                // Player-versus-player is a decision, not an accident: the two
                // seats must differ and must not be at peace. Everything else
                // (hordes, wildlife) stays on the vanilla faction rules.
                string mine = NetCoop.CurrentOwner;
                string theirs = NetCoop.OwnerOfSquad(targetHandle);
                if (theirs != null && mine != null)
                {
                    if (string.Equals(mine, theirs, StringComparison.Ordinal))
                        return EncResult(id, false, "那是自己的小队");
                    if (!NetPact.CanFight(mine, theirs))
                        return EncResult(id, false, "你们在停战，先解除再动手");
                }
                env.OrderTarget(group, target, false, true);
                return EncResult(id, true, Name(SquadAttack));
            }
        }

        private static object GroupOrThrow(Env env, int handle)
        {
            object group = env.ResolveGroup != null ? env.ResolveGroup(handle) : null;
            if (group == null) throw new InvalidOperationException("that group is gone");
            return group;
        }
    }
}
