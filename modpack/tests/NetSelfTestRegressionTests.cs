using System;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;

internal static class NetSelfTestRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        NetSelfTest.Result phase = new NetSelfTest.Result
        {
            Transport = true,
            Handshake = false,
            WorldReadySent = false,
            HostReceivedWorldReady = false,
            Baseline = false
        };
        check("network simulator: timeout names a handshake failure before world readiness",
            NetSelfTest.TimeoutStage(phase).Contains("握手"),
            NetSelfTest.TimeoutStage(phase));
        phase.Handshake = true;
        phase.WorldReadySent = true;
        phase.HostReceivedWorldReady = false;
        check("network simulator: timeout distinguishes host missing WorldReady",
            NetSelfTest.TimeoutStage(phase).Contains("房主")
            && NetSelfTest.TimeoutStage(phase).Contains("WorldReady"),
            NetSelfTest.TimeoutStage(phase));

        Type type = typeof(NetSession).Assembly.GetType("IFZ.ModPack.NetSelfTest");
        MethodInfo start = type == null ? null : type.GetMethod("Start", BindingFlags.Public | BindingFlags.Static);
        MethodInfo tick = type == null ? null : type.GetMethod("Tick", BindingFlags.Public | BindingFlags.Static);
        PropertyInfo running = type == null ? null : type.GetProperty("Running", BindingFlags.Public | BindingFlags.Static);
        PropertyInfo result = type == null ? null : type.GetProperty("LastResult", BindingFlags.Public | BindingFlags.Static);
        bool started = false;
        bool completed = false;
        bool passed = false;
        string summary = "simulator unavailable";
        int peers = NetPeerRegistry.Count;
        int roomLinks = NetRoom.Count;
        string owner = NetCoop.CurrentOwner;

        try
        {
            if (start != null && tick != null && running != null && result != null)
            {
                started = (bool)start.Invoke(null, null);
                for (int i = 0; started && i < 4000 && (bool)running.GetValue(null, null); i++)
                {
                    tick.Invoke(null, new object[] { 0.01f });
                    Thread.Sleep(1);
                }
                completed = started && !(bool)running.GetValue(null, null);
                object report = result.GetValue(null, null);
                if (report != null)
                {
                    Type reportType = report.GetType();
                    FieldInfo passedField = reportType.GetField("Passed");
                    FieldInfo summaryField = reportType.GetField("Summary");
                    FieldInfo transport = reportType.GetField("Transport");
                    FieldInfo handshake = reportType.GetField("Handshake");
                    FieldInfo worldReady = reportType.GetField("WorldReady");
                    FieldInfo baseline = reportType.GetField("Baseline");
                    FieldInfo heartbeat = reportType.GetField("Heartbeat");
                    passed = passedField != null && (bool)passedField.GetValue(report)
                        && transport != null && (bool)transport.GetValue(report)
                        && handshake != null && (bool)handshake.GetValue(report)
                        && worldReady != null && (bool)worldReady.GetValue(report)
                        && baseline != null && (bool)baseline.GetValue(report)
                        && heartbeat != null && (bool)heartbeat.GetValue(report);
                    if (summaryField != null) summary = summaryField.GetValue(report) as string ?? "";
                }
            }
            check("network simulator: loopback guest completes handshake, readiness, baseline and heartbeat",
                started && completed && passed, summary);
            check("network simulator: does not alter the live room or player ownership",
                NetPeerRegistry.Count == peers && NetRoom.Count == roomLinks
                    && NetCoop.CurrentOwner == owner,
                "the simulated guest must not create a player seat, colony or gameplay state");
        }
        catch (Exception e)
        {
            check("network simulator: loopback guest completes handshake, readiness, baseline and heartbeat",
                false, e.GetType().Name + ": " + e.Message);
        }
        finally
        {
            if (type != null)
            {
                MethodInfo cancel = type.GetMethod("Cancel", BindingFlags.Public | BindingFlags.Static);
                if (cancel != null) cancel.Invoke(null, null);
            }
        }
    }
}
