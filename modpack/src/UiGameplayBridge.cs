using System;
using UnityEngine;

namespace IFZ.ModPack
{
    internal static class UiGameplayBridge
    {
        private static bool _enabled, _ownsMenu;
        internal static void Apply(ModPackConfig config)
        {
            if (config == null || !config.Enabled) { RemoveAll(); return; }
            _enabled = true;
            NetEvents.OnItem -= ReceiveRoomEvent;
            NetEvents.OnItem += ReceiveRoomEvent;
            GameplayPresentation.Apply(config);
            _ownsMenu = config.Multiplayer == null || !config.Multiplayer.Enabled;
            if (_ownsMenu) NetMenus.Apply();
            NetMenus.SessionActive = () => NetPatches.SessionActive;
            NetMenus.ConnectionPending = () => NetPatches.ConnectionPending;
            NetMenus.Hosting = () => NetPatches.Hosting;
            NetMenus.MySeat = () => NetPatches.SessionActive ? NetPatches.CurrentSeat : GameplayColonies.LocalOwner;
            NetMenus.ColonyContent = GameplayPresentation.ColonySection;
            NetMenus.CommandsReady = () => NetPatches.WorldAuthority || NetPatches.GuestCommandsReady;
            NetMenus.CommandPending = NetPatches.HasPendingCommand;
            NetMenus.RepairColony = () => NetPatches.SubmitGameplayAction(null, 2);
            NetMenus.ConnectionStage = NetPatches.ConnectionStageLine;
            NetMenus.ShowModActions = () => { if (!ModActionHub.Show()) NetMenus.ActionFailed = true; };
            NativeGameplayModule.Apply();
            NativeGameplayModule.SquadSummary = GameplayPresentation.SquadSummary;
            NativeGameplayModule.SquadPreview = GameplayPresentation.SquadPreview;
            NativeGameplayModule.SubmitSquad = (target, action) => NetPatches.SubmitGameplayAction(target, action == "mine" ? (byte)1 : (byte)0);
            NativeGameplayModule.OpenColony = NetMenus.OpenColony;
            NativeGameplayModule.Repair = NetMenus.RepairColony;
            NativeGameplayModule.CanSubmit = () => (NetPatches.WorldAuthority || NetPatches.GuestCommandsReady)
                && !NetPatches.HasPendingCommand(NetCmd.GameplayAction);
            NativeGameplayModule.CanControl = CanControl;
            GameplayPresentation.RequestPerson = NetPatches.RequestPersonDetails;
            GameplayPresentation.NotificationSink = Notice;
            NativeMessageEntry.Unread = NetMenus.UnreadCount;
            NativeMessageEntry.OpenMessages = NetMenus.OpenMessages;
            NativeMessageEntry.OpenChat = NetMenus.OpenChat;
            NativeMessageEntry.OpenColony = NetMenus.OpenColony;
            NativeMessageEntry.InRoom = () => NetPatches.SessionActive;
            NativeMessageEntry.Apply();
        }

        private static bool CanControl(object target)
        {
            if (!GameBridge.Alive(target)) return false;
            if (!NetPatches.SessionActive)
                return GameBridge.IsPlayer(target) || Equals(GameBridge.Member(target, "IsClaimedByPlayer"), true);
            string owner = NetCoop.OwnerOfGroup(target) ?? NetCoop.OwnerOfStructure(target);
            return owner != null && owner == NetPatches.CurrentSeat;
        }

        internal static void Notice(string title, string body)
        {
            NetMenus.ReceiveMessage(title, body, "notice", "");
            NetMenus.ShowRoomFeedback(body, 8f);
            NativeMessageEntry.ShowNotice(title, body);
        }

        private static void ReceiveRoomEvent(NetEvents.Item item)
        {
            NetMenus.ReceiveMessage("房间动态", NetEvents.Line(item), "event", "");
        }

        internal static void Tick()
        {
            if (!_enabled) return;
            GameplayPresentation.Tick(Time.unscaledDeltaTime);
            NativeGameplayModule.Tick();
            NativeMessageEntry.Tick();
        }

        internal static void RemoveAll()
        {
            _enabled = false;
            NetEvents.OnItem -= ReceiveRoomEvent;
            NativeGameplayModule.RemoveAll(); NativeMessageEntry.RemoveAll(); GameplayPresentation.RemoveAll();
            if (_ownsMenu) NetMenus.RemoveAll();
            _ownsMenu = false;
            GameplayPresentation.NotificationSink = null; GameplayPresentation.RequestPerson = null;
            NetMenus.ColonyContent = null; NetMenus.RepairColony = null;
            NetMenus.ResetRoom();
        }
    }
}
