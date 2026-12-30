using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace IFZ.ModPack
{
    public static partial class NetMenus
    {
        public static Func<bool> CommandsReady;
        public static Func<byte, bool> CommandPending;
        public static Func<string> ConnectionStage;
        public static Func<string, int, string> ColonyContent;
        public static Action RepairColony;
        internal static Func<TradeTerms, bool> SubmitTrade;
        internal static Func<List<ManagementChoice>> TradeResources, TradeCarriers;
        internal static Func<string, float?> TradeStock;
        internal static Func<float?> TradeCapacity;

        internal sealed class TradeTerms
        {
            public string Recipient, Give, Want;
            public float GiveAmount, WantAmount;
            public int Escort;
        }
        internal sealed class ManagementChoice
        {
            public string Key, Label;
            public bool Enabled = true;
        }
        private sealed class MessageEntry
        {
            internal string Title, Body, Kind, Target;
            internal Action Handler;
            internal bool Read, ActiveTask;
        }
        private static readonly List<MessageEntry> Messages = new List<MessageEntry>();
        private static readonly Dictionary<string, MessageEntry> ActiveTasks = new Dictionary<string, MessageEntry>(StringComparer.Ordinal);
        private static int _messageRevision, _messagePage, _managementView, _colonySection, _colonyPage;
        private static object _messagesButton, _messagesButtonLabel, _colonyButton, _managementText, _managementCounter;
        private static object _managementPrevious, _managementNext, _connectionStageLabel;
        private static InlinePages _colonyLayout = new InlinePages();
        private static string _rosterQuery = "", _rosterDraft = "";
        private static int _rosterFilter;
        private static object _rosterInput;
        private static object _tradeGiveInput, _tradeWantInput, _tradePreview, _tradeGiveChoice, _tradeWantChoice, _tradeEscortChoice;
        private static object _repairColonyButton, _recallConvoyButton;
        private static string _tradeGive = "res_food_rations", _tradeWant = "", _tradeGiveText = "20", _tradeWantText = "0";
        private static int _tradeEscort, _pickerPage, _pickerGeneration;
        private static string _picker = "";
        private static float _messageClock;
        private sealed class ManagementEdit
        {
            internal object Input;
            internal int Slot, View, Tab, Caret, Anchor, Focus;
            internal bool Activating;
            internal float Expires;
        }
        private static ManagementEdit _managementEdit;
        private static Action<string> _recoverySelected;
        private static string _recoveryQuery = "", _recoveryDraft = "";
        private static object _recoveryInput;
        private static int _recoveryPage, _recoveryGeneration;
        private static bool _gameplayCanvasRequested;

        private const int ChatInputSlot = 4;
        private static object ManagementInput(int slot)
        {
            switch (slot)
            {
                case 0: return _rosterInput;
                case 1: return _tradeGiveInput;
                case 2: return _tradeWantInput;
                case 3: return _recoveryInput;
                case ChatInputSlot: return _chatInput;
                default: return null;
            }
        }

        private static int FocusedManagementSlot()
        {
            for (int slot = 0; slot <= ChatInputSlot; slot++)
            {
                object input = ManagementInput(slot);
                if (input != null && GameBridge.Member(input, "isFocused") is bool focused && focused
                    && NativeMount.Alive(input)) return slot;
            }
            return -1;
        }

        private static bool RadioInputFocused()
        {
            return _mountedOnGameplay && _gameplayCanvasRequested && FocusedManagementSlot() >= 0
                && PanelOpen && !DecisionPanel.InputBlocked;
        }

        private static ManagementEdit CaptureManagementEdit()
        {
            if (!PanelOpen) return null;
            int slot = FocusedManagementSlot();
            if (slot >= 0)
            {
                object input = ManagementInput(slot);
                // TMP initially selects the whole draft on a deferred activation.
                if (_managementEdit != null && _managementEdit.Activating && ReferenceEquals(_managementEdit.Input, input))
                    return _managementEdit;
                return new ManagementEdit { Input = input, Slot = slot, View = _managementView, Tab = _tab,
                    Caret = Convert.ToInt32(getMember(input, "caretPosition")),
                    Anchor = Convert.ToInt32(getMember(input, "selectionAnchorPosition")),
                    Focus = Convert.ToInt32(getMember(input, "selectionFocusPosition")) };
            }
            return _managementEdit != null && _managementEdit.View == _managementView && _managementEdit.Tab == _tab
                ? _managementEdit : null;
        }

        private static void RestoreManagementEdit(ManagementEdit edit)
        {
            if (edit == null || edit.View != _managementView || edit.Tab != _tab) return;
            edit.Input = ManagementInput(edit.Slot); edit.Activating = false;
            _managementEdit = edit; TickManagementEdit();
        }

        private static void TickManagementEdit()
        {
            if (DecisionPanel.InputBlocked)
            {
                if (_managementEdit != null && !_managementEdit.Activating) return;
                if (_managementEdit == null) _managementEdit = CaptureManagementEdit();
                if (_managementEdit == null) return;
                if (_managementEdit.Slot == ChatInputSlot) RememberChatDraft();
                else RememberManagementDraft();
                DeactivateChatInput(_managementEdit.Input);
                _managementEdit.Activating = false;
                return;
            }
            ManagementEdit edit = _managementEdit;
            if (edit == null) return;
            if (!PanelOpen || edit.View != _managementView || edit.Tab != _tab
                || !ReferenceEquals(edit.Input, ManagementInput(edit.Slot)) || !NativeMount.Alive(edit.Input))
            { CancelManagementEdit(); return; }
            if (!edit.Activating)
            {
                // A click immediately after dismissing a popup wins over its saved selection.
                if (!ReferenceEquals(CaptureManagementEdit(), edit)) { _managementEdit = null; return; }
                edit.Activating = true; edit.Expires = UnityEngine.Time.unscaledTime + .5f;
                edit.Input.GetType().GetMethod("ActivateInputField", Type.EmptyTypes)?.Invoke(edit.Input, null);
            }
            if (UnityEngine.Time.unscaledTime >= edit.Expires) { CancelManagementEdit(); return; }
            if (!Equals(getMember(edit.Input, "isFocused"), true)) return;
            int length = ReadInput(edit.Input).Length;
            Set(edit.Input, "caretPosition", Math.Max(0, Math.Min(length, edit.Caret)));
            Set(edit.Input, "selectionAnchorPosition", Math.Max(0, Math.Min(length, edit.Anchor)));
            Set(edit.Input, "selectionFocusPosition", Math.Max(0, Math.Min(length, edit.Focus)));
            _managementEdit = null;
        }

        private static void CancelManagementEdit()
        { if (_managementEdit != null) DeactivateChatInput(_managementEdit.Input); _managementEdit = null; }

        internal static int UnreadCount()
        {
            int count = 0; foreach (MessageEntry entry in Messages) if (!entry.Read) count++;
            foreach (MessageEntry entry in ActiveTasks.Values) if (!entry.Read && !Messages.Contains(entry)) count++;
            return count;
        }
        internal static int MessageCount() { return Messages.Count; }

        internal static void ReceiveMessage(string title, string body, string kind, string target)
        {
            if (string.IsNullOrWhiteSpace(body)) return;
            Messages.Add(new MessageEntry { Title = title ?? "通知", Body = body, Kind = kind ?? "notice", Target = target ?? "",
                Read = false });
            if (Messages.Count > 40) Messages.RemoveAt(0);
            _messageRevision++;
            RefreshMessageCaption();
        }

        private static void MarkMessagesRead(string kind)
        {
            bool changed = false;
            foreach (MessageEntry entry in Messages) if (!entry.Read && (kind == null || entry.Kind == kind)) { entry.Read = true; changed = true; }
            foreach (MessageEntry entry in ActiveTasks.Values) if (!entry.Read && (kind == null || entry.Kind == kind)) { entry.Read = true; changed = true; }
            if (!changed) return;
            _messageRevision++;
            RefreshMessageCaption();
        }

        private static bool MessageCurrent(MessageEntry entry)
        {
            if (Messages.Contains(entry)) return true;
            MessageEntry task;
            return entry.ActiveTask && ActiveTasks.TryGetValue(entry.Kind + ":" + entry.Target, out task)
                && ReferenceEquals(task, entry);
        }

        private static void MarkMessageRead(MessageEntry entry)
        {
            if (entry.Read || !MessageCurrent(entry)) return;
            entry.Read = true; _messageRevision++; RefreshMessageCaption();
        }

        private static void MarkTaskRead(string kind, string target)
        {
            MessageEntry entry;
            if (ActiveTasks.TryGetValue(kind + ":" + target, out entry)) MarkMessageRead(entry);
        }

        private static void RefreshMessageCaption()
        {
            int unread = UnreadCount();
            SetText(_messagesButtonLabel, unread == 0 ? "消息" : "消息 · 未读 " + unread);
        }

        private static void ResetManagement()
        {
            NativeMessageEntry.ResetSession();
            CancelManagementEdit(); DeactivateManagementInputs();
            Messages.Clear(); ActiveTasks.Clear(); _messageRevision = _messagePage = _managementView = _colonySection = _colonyPage = 0;
            _gameplayCanvasRequested = false;
            _rosterQuery = _rosterDraft = ""; _rosterFilter = 0; _picker = ""; _pickerPage = _tradeEscort = 0;
            _pickerGeneration++;
            _recoverySelected = null; _recoveryQuery = _recoveryDraft = ""; _recoveryPage = 0; _recoveryGeneration++;
            _tradeGive = "res_food_rations"; _tradeWant = ""; _tradeGiveText = "20"; _tradeWantText = "0";
            _messagesButton = _messagesButtonLabel = _colonyButton = _connectionStageLabel = null;
            _colonyLayout = new InlinePages(); ClearManagementBindings();
        }

        private static void ClearManagementBindings()
        {
            CancelManagementEdit();
            DeactivateManagementInputs();
            _managementText = _managementCounter = _managementPrevious = _managementNext = null;
            _rosterInput = _tradeGiveInput = _tradeWantInput = _tradePreview = null;
            _recoveryInput = null;
            _tradeGiveChoice = _tradeWantChoice = _tradeEscortChoice = null;
            _repairColonyButton = _recallConvoyButton = null;
        }

        private static void DeactivateManagementInputs()
        {
            for (int slot = 0; slot <= ChatInputSlot; slot++) DeactivateChatInput(ManagementInput(slot));
        }

        private static void RememberManagementDraft()
        {
            if (NativeMount.Alive(_tradeGiveInput)) _tradeGiveText = ReadInput(_tradeGiveInput);
            if (NativeMount.Alive(_tradeWantInput)) _tradeWantText = ReadInput(_tradeWantInput);
            if (NativeMount.Alive(_rosterInput)) _rosterDraft = ReadInput(_rosterInput);
            if (NativeMount.Alive(_recoveryInput)) _recoveryDraft = ReadInput(_recoveryInput);
        }

        public static void OpenColony() { OpenManagement(1); }
        private static void OpenColonyOnCurrentCanvas()
        { if (_gameplayCanvasRequested) OpenColonyInGame(); else OpenColony(); }
        public static void OpenMessages()
        {
            if (DecisionPanel.InputBlocked) return;
            _gameplayCanvasRequested = false;
            _managementView = 2;
            Open();
        }
        private static void OpenMessagesOnCurrentCanvas()
        { if (_gameplayCanvasRequested) OpenMessagesInGame(); else OpenMessages(); }
        internal static void OpenRecovery(Action<string> select)
        {
            if (!IsHost() || select == null) return;
            _recoverySelected = select; _recoveryGeneration++;
            _recoveryQuery = _recoveryDraft = ""; _recoveryPage = 0;
            OpenManagement(4);
        }
        public static void OpenChat()
        {
            if (DecisionPanel.InputBlocked) return;
            if (!IsSessionLive()) { OpenMessages(); return; }
            _gameplayCanvasRequested = false;
            _managementView = 0; _tab = 4; Open();
        }
        private static void OpenChatOnCurrentCanvas()
        { if (_gameplayCanvasRequested) OpenChatInGame(); else OpenChat(); }
        private static void OpenManagement(int view)
        {
            if (DecisionPanel.InputBlocked) return;
            _gameplayCanvasRequested = false;
            if (!EnsureGameplayMenu()) return;
            _managementView = view;
            Open();
        }

        private static bool EnsureGameplayMenu()
        {
            if (PanelOpen || _menuType == null) return true;
            object menu = NativeMount.CurrentMenu;
            if (!NativeMount.Alive(menu) || !_menuType.IsInstanceOfType(menu)) menu = FindLiveMenu();
            if (!NativeMount.Alive(menu)) return true;
            NativeMount.Remember(menu);
            object visibility = GameBridge.Member(menu, "panelToShow");
            if (visibility == null || IsActive(visibility)) return true;
            try
            {
                object switcher = GameBridge.Member(menu, "_escMenuSwitcher");
                MethodInfo open = switcher?.GetType().GetMethod("SwitchToEscMenu", Type.EmptyTypes);
                // Each native call may close one stacked panel before the menu can open.
                for (int i = 0; open != null && i < 8 && !DecisionPanel.InputBlocked; i++)
                {
                    open.Invoke(switcher, null);
                    if (IsActive(visibility)) return true;
                }
            }
            catch (Exception e) { ModPackLog.Warn("open native management menu: " + ModPackLog.Detail(e)); }
            NetPatches.PushNotice("请先关闭当前窗口，再打开基地管理或消息。", 8f);
            return false;
        }

        private static void BackFromManagement()
        {
            if (_managementView == 3)
            { _managementView = 0; _tab = 2; _picker = ""; RebuildBody(true); Refresh(); return; }
            if (_managementView > 0 && _builtForLive)
            { RememberManagementDraft(); _managementView = 0; _picker = ""; RebuildBody(true); Refresh(); }
            else Close();
        }

        private static void BuildManagementNavigation(object panel)
        {
            if (_managementView == 1)
            {
                string[] names = { "食品", "供暖", "居民诉求", "天气与防御", "事件记录" };
                for (int i = 0; i < names.Length; i++)
                {
                    int section = i; object label;
                    Control(panel, names[i], -308 + i * 154, 218, 146, 36, 15, delegate
                    { _colonySection = section; _colonyPage = 0; RebuildBody(true); Refresh(); }, section == _colonySection, out label);
                }
            }
            else
                Heading(panel, _managementView == 2 ? "消息与待办" : _managementView == 4 ? "交还离线基地" : "选择" + PickerTitle(), 19, -165, 218, 434, 36);
        }

        private static void BuildManagementBody(object panel)
        {
            if (_managementView == 3) { BuildPicker(panel); return; }
            if (_managementView == 2) { BuildMessages(panel); return; }
            if (_managementView == 4) { BuildRecovery(panel); return; }
            Section(panel, 0, -7, 764, 370);
            _managementText = Text(panel, "正在读取基地状态…", 15, 0, -7, 744, 350, "TopLeft");
            _managementPrevious = SmallButton(panel, "上一页", -323, -226, 118, 36, () => { _colonyPage = Math.Max(0, _colonyPage - 1); RefreshManagement(); });
            _managementCounter = Text(panel, "", 13, -207, -226, 94, 32, "Center");
            _managementNext = SmallButton(panel, "下一页", -91, -226, 118, 36, () => { _colonyPage++; RefreshManagement(); });
            _repairColonyButton = Button(panel, "维修全基地", 270, -226, 224, 40, CommandAction(NetCmd.GameplayAction, RepairColony));
            RefreshManagement();
        }

        private static void BuildMessages(object panel)
        {
            SynchronizeTasks(false);
            if (IsSessionLive()) SmallButton(panel, "房间聊天", 256, 166, 248, 36, OpenChatOnCurrentCanvas);
            Text(panel, "未读 " + UnreadCount() + " · 最近 " + Messages.Count + " 条", 14, -191, 166, 382, 32, "Left");
            Rule(panel, 0, 143, 764);
            var entries = new List<MessageEntry>(ActiveTasks.Values);
            for (int i = Messages.Count - 1; i >= 0; i--) if (!Messages[i].ActiveTask) entries.Add(Messages[i]);
            int pages = Math.Max(1, (entries.Count + 5) / 6);
            _messagePage = Math.Max(0, Math.Min(_messagePage, pages - 1));
            int start = _messagePage * 6;
            for (int i = start; i < entries.Count && i < start + 6; i++)
            {
                MessageEntry entry = entries[i];
                float y = 100 - (i - start) * 60;
                if (!entry.Read) Section(panel, 0, y, 780, 58, true);
                string caption = (entry.Read ? "" : "未读 · ") + entry.Title;
                object title = Text(panel, caption, 14, -118, y + 15, 526, 26, "Left");
                if (!entry.Read) NativeSkin.SkinAccent(title);
                object preview = Text(panel, "", 13, -118, y - 15, 526, 26, "Left");
                SetText(preview, NativeTypography.Cap(preview, EscapeRichText(entry.Body), 526, 26, 13));
                SmallButton(panel, entry.Kind == "recovery" && entry.ActiveTask
                    && entry.Handler != null && RecoveryTaskRegistry.Contains(entry.Target, entry.Handler) ? "执行" : "查看",
                    291, y, 182, 40,
                    delegate { OpenMessage(entry); });
            }
            if (entries.Count == 0) Text(panel, "暂无消息或待办。", 16, 0, 40, 744, 48, "Left");
            SmallButton(panel, "上一页", -322, -252, 120, 34, _messagePage > 0 ? (Action)(() => { _messagePage--; RebuildPanel(); }) : null);
            Text(panel, (_messagePage + 1) + " / " + pages, 13, -203, -252, 104, 32, "Center");
            SmallButton(panel, "下一页", -82, -252, 120, 34, _messagePage + 1 < pages ? (Action)(() => { _messagePage++; RebuildPanel(); }) : null);
            SmallButton(panel, "全部标为已读", 268, -252, 224, 34,
                UnreadCount() == 0 ? null : (Action)delegate { MarkMessagesRead(null); RebuildPanel(); });
        }

        private static List<MessageEntry> PendingMessages()
        {
            var entries = new List<MessageEntry>();
            foreach (RecoveryTaskRegistry.Entry recovery in RecoveryTaskRegistry.Snapshot())
                entries.Add(new MessageEntry
                {
                    Title = recovery.Label,
                    Body = recovery.Description,
                    Kind = "recovery",
                    Target = recovery.Key,
                    Handler = recovery.Handler
                });
            if (GameplayPersistence.HasUnsavedWarning)
                entries.Add(new MessageEntry
                {
                    Title = "未保存警告",
                    Body = "玩法进度未完整写入存档。查看失败原因后重新保存。",
                    Kind = "save-warning",
                    Target = "unsaved-warning"
                });

            string mine = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(mine)) return entries;
            foreach (NetPeer peer in NetPeerRegistry.Peers)
                if (peer != null && peer.Owner != mine && NetPact.HasAllianceOffer(peer.Owner, mine))
                    entries.Add(new MessageEntry { Title = "同盟邀请", Body = NetPeerRegistry.NameOf(peer.Owner) + " 请求与你结盟", Kind = "alliance", Target = peer.Owner });
            var offers = TradeOffers == null ? null : TradeOffers();
            if (offers != null) foreach (var offer in offers)
                if (offer.Target == mine && offer.ExpiresAt > UnityEngine.Time.unscaledTime)
                    entries.Add(new MessageEntry { Title = "待确认贸易", Body = NetPeerRegistry.NameOf(offer.Owner) + " 提出贸易", Kind = "trade", Target = offer.Id });
            return entries;
        }

        private static void OpenMessage(MessageEntry entry)
        {
            if (entry.ActiveTask && entry.Kind == "save-warning")
            {
                // Persistence owns the pending notice and clears it only on acknowledgement or a successful save.
                if (MessageCurrent(entry)) GameplayPersistence.ShowUnsavedWarning();
                return;
            }
            if (entry.ActiveTask && entry.Kind == "recovery")
            {
                ExecuteRecovery(entry);
                return;
            }
            if (entry.Kind == "chat")
            {
                _chatPage = 0; _chatReadingSnapshot = null;
                _chatReadingAnchor = -1; _chatReadingOffset = 0;
                OpenChatOnCurrentCanvas(); return;
            }
            if (entry.ActiveTask && entry.Kind == "trade") { Close(); ShowTradeProposal(entry.Target); return; }
            if (entry.ActiveTask && entry.Kind == "alliance")
            {
                _managementView = 0; _tab = 1; _rosterQuery = _rosterDraft = ""; _rosterFilter = 0;
                _diplomacyOwner = entry.Target; RebuildBody(true); Refresh();
                if (PanelOpen && !_builtForConnecting && _diplomacyOwner == entry.Target) MarkMessageRead(entry);
                return;
            }
            Close();
            int generation = _tradeDialogGeneration;
            Func<bool> current = () => generation == _tradeDialogGeneration;
            Action back = delegate
            {
                if (!current()) return;
                if (_mountedOnGameplay) OpenMessagesInGame(); else OpenMessages();
            };
            if (!DecisionPanel.ShowMessage(EscapeRichText(entry.Body), entry.Title, "返回", back, null,
                back, current, () => MarkMessageRead(entry))) back();
        }

        private static void ExecuteRecovery(MessageEntry entry)
        {
            if (entry == null || !entry.ActiveTask || !MessageCurrent(entry) || entry.Handler == null
                || !RecoveryTaskRegistry.Contains(entry.Target, entry.Handler)) return;
            Action handler = entry.Handler;
            Close();
            try { handler(); }
            catch (Exception e)
            {
                ModPackLog.Warn("recovery task action: " + ModPackLog.Detail(e));
                NetPatches.PushNotice("恢复操作未能完成，请稍后重试。", 8f);
            }
            SynchronizeTasks(false);
        }

        private static void TickMessages(float dt)
        {
            _messageClock += Math.Max(0f, dt);
            if (_messageClock < 1f) return; _messageClock = 0f;
            SynchronizeTasks(true);
        }

        internal static void SynchronizeTasks(bool notify)
        {
            var current = new HashSet<string>(StringComparer.Ordinal);
            foreach (MessageEntry task in PendingMessages())
            {
                string key = task.Kind + ":" + task.Target; current.Add(key);
                if (!ActiveTasks.ContainsKey(key))
                {
                    task.ActiveTask = true; ActiveTasks[key] = task;
                    Messages.Add(task); if (Messages.Count > 40) Messages.RemoveAt(0);
                    _messageRevision++;
                    if (notify) NativeMessageEntry.ShowNotice(task.Title, task.Body);
                }
                else
                {
                    MessageEntry existing = ActiveTasks[key];
                    if (existing.Title != task.Title || existing.Body != task.Body)
                    { existing.Title = task.Title; existing.Body = task.Body; _messageRevision++; }
                    existing.Handler = task.Handler;
                }
            }
            foreach (string key in new List<string>(ActiveTasks.Keys))
                if (!current.Contains(key))
                {
                    MessageEntry task = ActiveTasks[key]; ActiveTasks.Remove(key);
                    task.ActiveTask = false; task.Read = true;
                    if (task.Kind == "trade")
                    { task.Title = "贸易已处理或失效"; task.Body += "\n该请求已处理、撤回或过期。"; }
                    else if (task.Kind == "alliance")
                    { task.Title = "同盟邀请已处理或失效"; task.Body += "\n该请求已处理、撤回或过期。"; }
                    else if (task.Kind == "save-warning")
                    { task.Title = "未保存警告（历史）"; task.Body = "此前有一次模组进度未完整保存。请以最近一次保存结果为准。"; }
                    else
                    { task.Title = "恢复任务已处理"; task.Body += "\n当前无需继续重试。"; task.Handler = null; }
                    _messageRevision++;
                }
            RefreshMessageCaption();
        }

        private static void RefreshManagement()
        {
            RefreshMessageCaption();
            SetText(_connectionStageLabel, CallText(ConnectionStage, "正在连接房主"));
            if (_managementView == 1 && _managementText != null)
            {
                SetControlEnabled(_repairColonyButton, RepairColony != null && CanCommand(NetCmd.GameplayAction));
                string owner = MySeat == null ? null : MySeat();
                string body = ColonyContent == null ? "基地状态暂不可用，请稍后重试。" : ColonyContent(owner, _colonySection);
                RenderInlinePages(_managementText, _managementCounter, _managementPrevious, _managementNext,
                    _colonyLayout.Measure(_managementText, EscapeRichText(body ?? "等待房主同步基地状态。"), 744, 350), ref _colonyPage);
            }
        }

        private static void BuildRosterSearch(object panel)
        {
            _rosterInput = FormInput(panel, "姓名或身份", _rosterDraft, -274, 113, 216, 80);
            SmallButton(panel, "搜索", -122, 113, 80, 38, delegate
            { _rosterQuery = ReadInput(_rosterInput).Trim(); ListPages[1] = 0; RebuildPanel(); });
            string[] names = { "全部", "在线", "历史" };
            for (int i = 0; i < names.Length; i++)
            {
                int filter = i; object label;
                Control(panel, names[i], -335 + i * 100, -253, 92, 34, 14, delegate
                { RememberManagementDraft(); _rosterFilter = filter; ListPages[1] = 0; RebuildPanel(); }, filter == _rosterFilter, out label);
            }
        }

        private static object FormInput(object parent, string placeholder, string value, float x, float y, float width, int limit)
        {
            object input = ChatInputBox(parent, placeholder, x, y, width);
            Set(input, "characterLimit", limit); SetInput(input, value); return input;
        }

        private static void BuildRecovery(object panel)
        {
            if (!IsHost()) { Text(panel, "只有房主能交还旧基地。", 16, 0, 100, 744, 48, "Left"); return; }
            Text(panel, "选择要交还的基地，再核对接收玩家的身份码。", 14, 0, 166, 744, 40, "Left");
            _recoveryInput = FormInput(panel, "姓名或身份", _recoveryDraft, -106, 114, 532, 80);
            SmallButton(panel, "搜索", 274, 114, 216, 40, delegate
            { _recoveryQuery = ReadInput(_recoveryInput).Trim(); _recoveryPage = 0; RebuildPanel(); });
            var owners = NetPeerRegistry.UnlinkedColonies();
            string query = _recoveryQuery;
            if (!string.IsNullOrEmpty(query)) owners.RemoveAll(owner => owner.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0
                && NetPeerRegistry.NameOf(owner).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0);
            int pages = Math.Max(1, (owners.Count + 7) / 8);
            _recoveryPage = Math.Max(0, Math.Min(_recoveryPage, pages - 1));
            int generation = _recoveryGeneration;
            for (int i = _recoveryPage * 8; i < owners.Count && i < (_recoveryPage + 1) * 8; i++)
            {
                string owner = owners[i]; NetBases.Base home = NetBases.Of(owner);
                string caption = NetPeerRegistry.NameOf(owner) + " · " + owner
                    + (home == null ? " · 暂无总部" : " · 总部（" + home.X.ToString("0") + ", " + home.Z.ToString("0") + "）");
                object row = Button(panel, caption, 0, 68 - (i % 8) * 40, 744, 34, delegate
                {
                    if (!IsHost() || generation != _recoveryGeneration || !NetPeerRegistry.UnlinkedColonies().Contains(owner))
                    { ShowRoomFeedback("该基地的状态已变化，请重新选择。"); return; }
                    _recoverySelected?.Invoke(owner);
                });
                NativeTypography.RegisterControl(FindComponent(row, _buttonType), 34f, _panelTextScale, 39f);
                SetName(row, "Recovery identity");
            }
            if (owners.Count == 0) Text(panel, "没有符合条件的离线基地。", 16, 0, 20, 744, 48, "Left");
            SmallButton(panel, "上一页", -300, -252, 150, 34, _recoveryPage > 0 ? (Action)(() => { _recoveryPage--; RebuildBody(false); }) : null);
            Text(panel, (_recoveryPage + 1) + " / " + pages + " · 共 " + owners.Count + " 项", 13, 0, -252, 260, 32, "Center");
            SmallButton(panel, "下一页", 300, -252, 150, 34, _recoveryPage + 1 < pages ? (Action)(() => { _recoveryPage++; RebuildBody(false); }) : null);
        }

        private static void BuildTradeForm(object panel)
        {
            Heading(panel, "车队货单", 18, -169, 166, 426, 32);
            Heading(panel, "在途车队", 18, 225, 166, 314, 32);
            Rule(panel, -169, 143, 426); Rule(panel, 225, 143, 314);
            Button(panel, "选择收件人", -291, 111, 182, 36, () => OpenPicker("recipient"));
            _tradeValues[0] = Text(panel, "", 14, -73, 111, 226, 38, "Left");
            _tradeGiveChoice = Button(panel, "选择运出物资", -277, 59, 210, 38, () => OpenPicker("give"));
            _tradeGiveInput = FormInput(panel, "运出数量", _tradeGiveText, -65, 59, 190, 12);
            _tradeWantChoice = Button(panel, "选择返程物资", -277, 7, 210, 38, () => OpenPicker("want"));
            _tradeWantInput = FormInput(panel, "返程数量", _tradeWantText, -65, 7, 190, 12);
            _tradeEscortChoice = Button(panel, "选择承运小队", -169, -45, 426, 38, () => OpenPicker("escort"));
            _tradePreview = Text(panel, "", 13, -169, -104, 426, 64, "TopLeft");
            _sendConvoyButton = Button(panel, "提出贸易", -277, -167, 210, 42, SendTradeForm);
            _recallConvoyButton = Button(panel, "召回车队", -56, -167, 200, 42, CommandAction(NetCmd.RecallConvoy, RecallConvoy));
            _tradeOffersLabel = Text(panel, "", 13, -169, -207, 426, 22, "Left");
            Button(panel, "待确认贸易", -169, -244, 426, 32, WithClosedPanel(ShowTradeOffers));
            _tradeStatusLabel = Text(panel, "", 14, 225, 106, 314, 66, "TopLeft");
            Section(panel, 225, -54, 330, 244);
            _tradeDetailsLabel = Text(panel, "", 14, 225, -54, 314, 228, "TopLeft");
            _tradePreviousButton = SmallButton(panel, "货单上一页", 128, -224, 120, 36, () => { _tradeDetailsPage = Math.Max(0, _tradeDetailsPage - 1); RefreshTradeForm(); });
            _tradePageLabel = Text(panel, "", 13, 225, -224, 62, 32, "Center");
            _tradeNextButton = SmallButton(panel, "货单下一页", 322, -224, 120, 36, () => { _tradeDetailsPage++; RefreshTradeForm(); });
            RefreshTradeForm();
        }

        internal static TradeTerms ReadTradeTerms(string target, string give, string giveText, string want, string wantText, int escort)
        {
            float outgoing, incoming;
            if (string.IsNullOrWhiteSpace(target) || string.IsNullOrEmpty(give) || !give.StartsWith("res_", StringComparison.Ordinal)
                || !float.TryParse(giveText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out outgoing)
                || !float.TryParse(wantText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out incoming)
                || float.IsNaN(outgoing) || float.IsInfinity(outgoing) || outgoing <= 0 || outgoing > NetTrade.MaxCargo
                || float.IsNaN(incoming) || float.IsInfinity(incoming) || incoming < 0 || incoming > NetTrade.MaxCargo || escort < 0) return null;
            if (string.IsNullOrEmpty(want) != (incoming == 0) || give == want) return null;
            return new TradeTerms { Recipient = target, Give = give, GiveAmount = outgoing, Want = want ?? "", WantAmount = incoming, Escort = escort };
        }

        private static void SendTradeForm()
        {
            RememberManagementDraft();
            if (!CanCommand(NetCmd.Trade)) { ShowRoomFeedback("世界尚未同步完成或仍有提案等待房主确认。"); ActionFailed = true; return; }
            TradeTerms terms = ReadTradeTerms(TradeTarget == null ? null : TradeTarget(), _tradeGive, _tradeGiveText, _tradeWant, _tradeWantText, _tradeEscort);
            if (terms == null) { ShowRoomFeedback("请填写有效数量：运出大于 0、最多 500；赠送时返程数量填 0。", 10); return; }
            if (IsPending(NetCmd.Trade)) return;
            if (SubmitTrade == null || !SubmitTrade(terms)) { ActionFailed = true; return; }
            RefreshTradeForm();
        }

        private static bool IsPending(byte kind) { return CommandPending != null && CommandPending(kind); }
        private static bool ReadyForCommands() { return CommandsReady == null || CommandsReady(); }
        private static bool CanCommand(byte kind) { return ReadyForCommands() && !IsPending(kind); }
        private static Action CommandAction(byte kind, Action action)
        {
            if (action == null) return null;
            return delegate
            {
                if (!CanCommand(kind))
                { ActionFailed = true; ShowRoomFeedback(ReadyForCommands() ? "请求已提交，正在等待房主确认。" : "世界尚未同步完成，请稍后重试。"); return; }
                action();
            };
        }

        private static void RefreshTradeForm()
        {
            if (_tradeGiveInput == null) return;
            string target = TradeTarget == null ? null : TradeTarget(); NetPeer recipient = NetPeerRegistry.Of(target);
            SetText(_tradeValues[0], recipient == null ? "尚未选择" : UiText.ClipMiddle(EscapeRichText(recipient.Name), 226f / NativeTypography.FontSize(_tradeValues[0], 14f) - 1f));
            string give = NetRegions.Friendly(_tradeGive), want = _tradeWant.Length == 0 ? "赠送，无返程货物" : NetRegions.Friendly(_tradeWant);
            float? stock = TradeStock == null ? null : TradeStock(_tradeGive), capacity = TradeCapacity == null ? null : TradeCapacity();
            string body = "运出：" + give + " · 库存 " + (stock.HasValue ? stock.Value.ToString("0.##", CultureInfo.InvariantCulture) : "待同步")
                + "\n返程：" + want + " · 运力 " + (capacity.HasValue ? capacity.Value.ToString("0.##", CultureInfo.InvariantCulture) : "待房主确认")
                + "\n承运：" + CarrierName(_tradeEscort);
            SetText(_tradePreview, NativeTypography.Cap(_tradePreview, EscapeRichText(body), 426, 64, 13));
            SetControlEnabled(_sendConvoyButton, SubmitTrade != null && recipient != null && recipient.Active && ReadyForCommands() && !IsPending(NetCmd.Trade));
            SetControlEnabled(_recallConvoyButton, RecallConvoy != null && CanCommand(NetCmd.RecallConvoy));
            string status = "收货玩家：" + (recipient == null ? "尚未选择" : recipient.Name + " · " + recipient.Owner)
                + "\n运出货物：" + give + " × " + (NativeMount.Alive(_tradeGiveInput) ? ReadInput(_tradeGiveInput) : _tradeGiveText)
                + "\n带回货物：" + want + (_tradeWant.Length == 0 ? "" : " × " + (NativeMount.Alive(_tradeWantInput) ? ReadInput(_tradeWantInput) : _tradeWantText))
                + "\n承运小队：" + CarrierName(_tradeEscort)
                + "\n\n" + NetRegions.TradeHintLine(MySeat == null ? null : MySeat())
                + "\n\n在途车队\n" + CallText(TradeStatus, "暂无在途车队。");
            string feedback = !ReadyForCommands() ? "世界尚未同步完成，货单已保留。"
                : IsPending(NetCmd.Trade) ? "提案已提交，等待房主确认。"
                : IsPending(NetCmd.TradeDecision) ? "答复已提交，等待房主确认。"
                : IsPending(NetCmd.RecallConvoy) ? "召回请求已提交，等待房主确认。"
                : "发起和接受贸易均由房主校验。资源在双方确认后装车。";
            SetText(_tradeStatusLabel, NativeTypography.Cap(_tradeStatusLabel, feedback, 314, 66, 14));
            RenderInlinePages(_tradeDetailsLabel, _tradePageLabel, _tradePreviousButton, _tradeNextButton,
                _tradePageLayout.Measure(_tradeDetailsLabel, EscapeRichText(status), 314, 228), ref _tradeDetailsPage);
            int incoming = 0, outgoing = 0; var offers = TradeOffers == null ? null : TradeOffers(); string mine = MySeat == null ? null : MySeat();
            if (offers != null) foreach (var offer in offers) if (offer.ExpiresAt > UnityEngine.Time.unscaledTime)
            { if (offer.Target == mine) incoming++; else if (offer.Owner == mine) outgoing++; }
            SetText(_tradeOffersLabel, "待答复 " + incoming + " · 等待对方 " + outgoing);
        }

        private static string CarrierName(int handle)
        {
            if (handle == 0) return "自动选择空闲小队";
            var choices = TradeCarriers == null ? null : TradeCarriers();
            if (choices != null) foreach (var choice in choices) if (choice.Key == handle.ToString(CultureInfo.InvariantCulture)) return choice.Label;
            return "原小队已离开，请重新选择";
        }

        private static string PickerTitle()
        { return _picker == "give" ? "运出物资" : _picker == "want" ? "返程物资" : _picker == "escort" ? "承运小队" : "收件人"; }
        private static void OpenPicker(string picker)
        { RememberManagementDraft(); _picker = picker; _pickerPage = 0; _managementView = 3; RebuildBody(true); Refresh(); }

        private static List<ManagementChoice> CurrentPickerChoices(string picker)
        {
            var choices = new List<ManagementChoice>();
            if (picker == "recipient")
            {
                string mine = MySeat == null ? null : MySeat();
                foreach (NetPeer peer in NetPeerRegistry.Peers) if (peer != null && peer.Active && peer.Owner != mine)
                    choices.Add(new ManagementChoice { Key = peer.Owner, Label = peer.Name + " · " + peer.Owner });
            }
            else
            {
                Func<List<ManagementChoice>> source = picker == "escort" ? TradeCarriers : TradeResources;
                List<ManagementChoice> available = source == null ? null : source();
                if (available != null) foreach (ManagementChoice choice in available) if (choice != null) choices.Add(choice);
            }
            if (picker == "want") choices.Insert(0, new ManagementChoice { Key = "", Label = "赠送，无返程货物" });
            if (picker == "escort") choices.Insert(0, new ManagementChoice { Key = "0", Label = "自动选择空闲小队" });
            return choices;
        }

        private static void BuildPicker(object panel)
        {
            string picker = _picker; int generation = ++_pickerGeneration;
            List<ManagementChoice> choices = CurrentPickerChoices(picker);
            string selected = picker == "recipient" ? TradeTarget?.Invoke() : picker == "give" ? _tradeGive
                : picker == "want" ? _tradeWant : _tradeEscort.ToString(CultureInfo.InvariantCulture);
            int pages = Math.Max(1, (choices.Count + 7) / 8); _pickerPage = Math.Max(0, Math.Min(_pickerPage, pages - 1));
            for (int i = _pickerPage * 8; i < choices.Count && i < (_pickerPage + 1) * 8; i++)
            {
                ManagementChoice choice = choices[i];
                Control(panel, choice.Label, 0, 144 - (i % 8) * 48, 744, 40, 15, choice.Enabled ? (Action)delegate
                {
                    if (!PanelOpen || _managementView != 3 || _picker != picker || generation != _pickerGeneration) return;
                    bool valid = false;
                    foreach (ManagementChoice current in CurrentPickerChoices(picker))
                        if (current.Key == choice.Key && current.Enabled) { valid = true; break; }
                    if (!valid)
                    { ActionFailed = true; ShowRoomFeedback("该对象已离线、离开或不可用，请重新选择。"); RebuildBody(false); return; }
                    if (picker == "recipient") { if (SelectTradeTarget == null || !Run(() => SelectTradeTarget(choice.Key))) return; }
                    else if (picker == "give") _tradeGive = choice.Key;
                    else if (picker == "want") { _tradeWant = choice.Key; if (_tradeWant.Length == 0) _tradeWantText = "0"; else if (_tradeWantText == "0") _tradeWantText = "10"; }
                    else if (picker == "escort") int.TryParse(choice.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _tradeEscort);
                    _managementView = 0; _tab = 2; RebuildBody(true); Refresh();
                } : null, choice.Key == selected);
            }
            if (choices.Count == 0) Text(panel, "当前没有可选对象。", 16, 0, 60, 744, 48, "Left");
            SmallButton(panel, "上一页", -300, -252, 150, 34, _pickerPage > 0 ? (Action)(() => { _pickerPage--; RebuildBody(true); }) : null);
            Text(panel, (_pickerPage + 1) + " / " + pages, 13, 0, -252, 160, 32, "Center");
            SmallButton(panel, "下一页", 300, -252, 150, 34, _pickerPage + 1 < pages ? (Action)(() => { _pickerPage++; RebuildBody(true); }) : null);
        }
    }
}
