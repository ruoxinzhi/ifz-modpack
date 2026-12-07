using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// 诱饵 / 地雷 / 一键维修的官方入口。
    ///
    /// 自建 HUD 撤掉后，三个动作只登记在 ModPackHud 里，没有任何控件读取，等于
    /// 功能断链。这里让 AvailableActions() 真正有消费者：把当前动作交给
    /// DecisionPanel.ShowActions，用游戏自己的 DecisionPopup 按钮呈现。
    /// 玩家在 Esc 菜单里点「Mod 操作」打开，键盘、坐标、字体全部归官方。
    /// </summary>
    public static class ModActionHub
    {
        /// <summary>没有可执行动作时给玩家的说明，避免弹一个空窗口。</summary>
        internal const string EmptyHint =
            "没有可执行的操作：先选小队，或检查受损建筑。";

        public static bool Show()
        {
            if (DecisionPanel.Active)
            {
                NetPatches.PushNotice("先处理完眼前的决定，再看 Mod 操作", 6f);
                return false;
            }
            List<KeyValuePair<string, Action>> actions = ModPackHud.AvailableActions();
            if (GameplayPersistence.HasUnsavedWarning)
            {
                if (actions == null) actions = new List<KeyValuePair<string, Action>>();
                actions.Add(new KeyValuePair<string, Action>("查看未保存警告", GameplayPersistence.ShowUnsavedWarning));
            }
            if (actions == null || actions.Count == 0)
            {
                NetPatches.PushNotice(EmptyHint, 6f);
                return false;
            }
            string text = ComposeText(actions);
            bool shown = DecisionPanel.ShowActions(text, "Mod 操作", actions, null);
            if (!shown)
            {
                NetPatches.PushNotice("官方弹窗暂时打不开，操作没被触发", 6f);
                return false;
            }
            return true;
        }

        /// <summary>状态在正文，动作名只在按钮上：一行一个，不重复写编号。</summary>
        internal static string ComposeText(List<KeyValuePair<string, Action>> actions)
        {
            string body = ModPackHud.Combine();
            if (actions == null || actions.Count == 0)
                return string.IsNullOrEmpty(body) ? EmptyHint : body + "\n\n" + EmptyHint;
            if (string.IsNullOrEmpty(body))
                return "选一个操作：";
            return body;
        }
    }
}
