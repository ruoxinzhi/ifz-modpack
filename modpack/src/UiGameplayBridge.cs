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
            NativeWeatherPanel.Apply();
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
            NativeGameplayModule.Apply();
            NativeGameplayModule.SquadSummary = GameplayPresentation.SquadSummary;
            NativeGameplayModule.SquadPreview = GameplayPresentation.SquadPreview;
            NativeGameplayModule.DeploymentState = GameplayPresentation.DeploymentState;
            NativeGameplayModule.CancelDeployment = NetPatches.SubmitGameplayPlacementCancel;
            NativeGameplayModule.OpenColony = NetMenus.OpenColony;
            NativeGameplayModule.Repair = NetMenus.RepairColony;
            NativeGameplayModule.CanSubmit = () => (NetPatches.WorldAuthority || NetPatches.GuestCommandsReady)
                && !NetPatches.HasPendingCommand(NetCmd.GameplayAction)
                && !NetPatches.HasPendingCommand(NetCmd.GameplayPlacement);
            NativeGameplayModule.CanControl = CanControl;
            NativeGameplayModule.ShowStructureModule = CanControlStructure;
            NativeGameplayModule.RefreshStructurePanel = NetRecruit.RefreshPanel;
            NativeGameplayPlacement.CanControl = CanControl;
            NativeGameplayPlacement.IsWorldCursor = IsWorldCursor;
            NativeGameplayPlacement.HasActiveDecoyFor = GameplayPresentation.DecoyActiveFor;
            NativeGameplayPlacement.CanSubmit = NativeGameplayModule.CanSubmit;
            NativeGameplayPlacement.Submit = NetPatches.SubmitGameplayPlacement;
            NativeGameplayPlacement.CancelDecoy = target => NetPatches.SubmitGameplayAction(target, 0);
            GameplayPresentation.RequestPerson = NetPatches.RequestPersonDetails;
            GameplayPresentation.NotificationSink = Notice;
            NativeMessageEntry.Unread = NetMenus.UnreadCount;
            NativeMessageEntry.OpenMessages = NetMenus.OpenMessages;
            NativeMessageEntry.OpenChat = NetMenus.OpenChat;
            NativeMessageEntry.OpenMessagesInGame = NetMenus.OpenMessagesInGame;
            NativeMessageEntry.OpenChatInGame = NetMenus.OpenChatInGame;
            NativeMessageEntry.OpenColony = NetMenus.OpenColonyInGame;
            NativeMessageEntry.InRoom = () => NetPatches.SessionActive;
            NativeMessageEntry.Apply();
        }

        internal static bool CanControlStructure(object target)
        {
            if (!GameBridge.Alive(target) || !Equals(GameBridge.Member(target, "IsClaimedByPlayer"), true)
                || Equals(GameBridge.Member(target, "IsNpcStructure"), true)
                || Equals(GameBridge.Member(target, "IsDeconstructing"), true)
                || GameBridge.IsDemolishedOrRubble(target)) return false;
            if (!NetPatches.SessionActive) return NetPatches.WorldAuthority && !NetPatches.ConnectionPending;
            string owner = NetCoop.OwnerOfStructure(target);
            if (string.IsNullOrEmpty(owner) || owner != NetPatches.CurrentSeat) return false;
            // The lookup by structure also retains fallen headquarters after a move.
            return !Equals(GameBridge.Member(target, "IsHq"), true)
                || NetBases.Of(owner)?.Key == NetHeadquarters.Key(target);
        }

        private static bool CanControl(object target)
        {
            if (!GameBridge.Alive(target)) return false;
            if (!NetPatches.SessionActive) return GameBridge.IsPlayer(target);
            string owner = NetCoop.OwnerOfGroup(target);
            return !string.IsNullOrEmpty(owner) && owner == NetPatches.CurrentSeat;
        }

        private static bool IsWorldCursor(object instance)
        {
            if (instance == null) return false;
            Type gameCursor = ReflectionUtil.FindType("GameInput.GameCursor");
            if (gameCursor != null && gameCursor.IsInstanceOfType(instance)) return true;
            Type defaultCursor = ReflectionUtil.FindType("GameInput.DefaultGameCursor");
            return defaultCursor != null && defaultCursor.IsInstanceOfType(instance);
        }

        internal static void Notice(string title, string body)
        {
            NetMenus.ReceiveMessage(title, body, "notice", "");
            NetMenus.ShowRoomFeedback(body, 8f);
            NativeMessageEntry.ShowNotice(title, body);
            if (title == "布雷结果" || title == "布雷完成"
                || title == "诱饵结果" || title == "诱饵完成" || title == "训练完成")
                ModPackHud.SetStatus(title + "：" + body, 10f);
        }

        private static void ReceiveRoomEvent(NetEvents.Item item)
        {
            NetMenus.ReceiveMessage("房间动态", NetEvents.Line(item), "event", "");
        }

        internal static void Tick()
        {
            if (!_enabled) return;
            EnvironmentModel.Refresh(false);
            GameplayPresentation.Tick(Time.unscaledDeltaTime);
            NativeGameplayModule.Tick();
            NativeMessageEntry.Tick();
        }

        internal static void RemoveAll()
        {
            _enabled = false;
            NetEvents.OnItem -= ReceiveRoomEvent;
            NativeGameplayModule.RemoveAll(); NativeMessageEntry.RemoveAll();
            NativeWeatherPanel.RemoveAll(); GameplayPresentation.RemoveAll();
            if (_ownsMenu) NetMenus.RemoveAll();
            _ownsMenu = false;
            GameplayPresentation.NotificationSink = null; GameplayPresentation.RequestPerson = null;
            NetMenus.ColonyContent = null; NetMenus.RepairColony = null;
            NetMenus.ResetRoom();
        }
    }
}
