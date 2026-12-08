using System;
using System.Reflection;
using IFZ.ModPack;

internal static class UiAuthorityRectificationRegressionTests
{
    private static bool Ok(NetMessage result)
    { var reader = new NetReader(result.Payload); reader.U16(); return reader.Bool(); }
    internal static void Run(Action<string, bool, string> check)
    {
        var env = new NetCmd.Env { ResolveGroup = handle => new object() };
        int actions = 0, reads = 0;
        typeof(NetCmd.Env).GetField("GameplayAction")?.SetValue(env, (Func<byte, object, string>)((kind, target) => { actions++; return null; }));
        typeof(NetCmd.Env).GetField("CanInspectPerson")?.SetValue(env, (Func<string, bool>)(id => { reads++; return id == "person-owned"; }));
        string keep = NetCoop.CurrentOwner;
        try
        {
            NetCoop.Enter("p1"); NetCoop.NoteSquadOwner(917001, "p1"); NetCoop.NoteSquadOwner(917002, "p2");
            Func<byte, int, NetMessage> action = (kind, handle) => new NetMessage(NetMsg.Command, new NetWriter().U16(9).U8(34).U8(kind).I32(handle).Build());
            check("UI authority: owned squad action executes once on authoritative command path", Ok(NetCmd.Execute(action(1, 917001), env)) && actions == 1, "actions=" + actions);
            check("UI authority: foreign squad action cannot spend or mutate another colony", !Ok(NetCmd.Execute(action(1, 917002), env)) && actions == 1, "actions=" + actions);
            check("UI authority: unsupported gameplay action cannot reach world mutation", !Ok(NetCmd.Execute(action(255, 917001), env)) && actions == 1, "");
            check("UI authority: colony repair does not require an unrelated selected squad", Ok(NetCmd.Execute(action(2, 0), env)) && actions == 2, "");
            Func<string, NetMessage> inspect = id => new NetMessage(NetMsg.Command, new NetWriter().U16(10).U8(33).Text(id).Build());
            check("UI authority: own person has a validated on-demand query path", Ok(NetCmd.Execute(inspect("person-owned"), env)) && reads == 1, "reads=" + reads);
            check("UI authority: person outside current colony is refused", !Ok(NetCmd.Execute(inspect("person-foreign"), env)) && reads == 2, "");
            check("UI authority: empty identity cannot invoke a person lookup", !Ok(NetCmd.Execute(inspect(""), env)) && reads == 2, "");
            check("UI authority: excessive identity cannot invoke a person lookup", !Ok(NetCmd.Execute(inspect(new string('a', 257)), env)) && reads == 2, "");
        }
        finally
        {
            NetCoop.Enter(keep);
            var owners = (System.Collections.IDictionary)typeof(NetCoop).GetField("SquadOwner", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            owners.Remove(917001); owners.Remove(917002);
        }
    }
}
