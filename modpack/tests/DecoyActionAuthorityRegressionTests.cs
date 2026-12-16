using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class DecoyActionAuthorityRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static void Run(Action<string, bool, string> check)
    {
        FieldInfo applied = Field(typeof(DecoyPatches), "_applied");
        FieldInfo settings = Field(typeof(DecoyPatches), "_s");
        FieldInfo ground = Field(typeof(DecoyPatches), "_groundTarget");
        FieldInfo factory = Field(typeof(DecoyPatches), "GroundTargetFactory");
        FieldInfo destroyer = Field(typeof(DecoyPatches), "GroundTargetDestroyer");
        var oldPatchState = new Dictionary<FieldInfo, object>
        {
            { applied, applied.GetValue(null) },
            { settings, settings.GetValue(null) },
            { ground, ground.GetValue(null) },
            { factory, factory.GetValue(null) },
            { destroyer, destroyer.GetValue(null) }
        };
        var controlState = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(DecoyControl).GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) controlState[field] = field.GetValue(null);
        IDictionary assignments = (IDictionary)Field(typeof(DecoyPatches), "AssignedTargets").GetValue(null);
        var oldAssignments = new Dictionary<object, object>();
        foreach (DictionaryEntry entry in assignments) oldAssignments[entry.Key] = entry.Value;
        Rect oldBound = MapEssentials.Map.RawBound;
        int created = 0, destroyed = 0;
        float paid = 0f;
        var section = new DecoySection
        {
            Enabled = true,
            RadiusMeters = 100f,
            DurationHours = 3f,
            AmmoPerHour = 8f,
            CooldownHours = 1f
        };
        var squad = new Gameplay.Units.Group { StubPos = new Vector3(4f, 0f, 8f) };

        try
        {
            DecoyControl.Reset();
            assignments.Clear();
            MapEssentials.Map.RawBound = new Rect(-100f, -100f, 200f, 200f);
            applied.SetValue(null, true);
            settings.SetValue(null, section);
            factory.SetValue(null, new Func<Vector3, object>(position =>
            {
                created++;
                return new Vector3(position.x, position.y, position.z);
            }));
            destroyer.SetValue(null, new Action<object>(target => destroyed++));

            Vector3 anywhereOnMap = new Vector3(82f, 0f, -77f);
            string refusal = DecoyPatches.TryStartAt(squad, "p0", anywhereOnMap, section, 100f,
                100f, amount => { paid += amount; return true; });
            object target = DecoyControl.TargetFor(new Vector3(20f, 0f, -10f),
                DecoyControl.Position, section);
            check("Decoy placement: a selected squad can bait at any map coordinate",
                refusal == null && DecoyControl.Active && DecoyControl.Owner == "p0"
                    && DecoyControl.Position.x == 82f && DecoyControl.Position.z == -77f
                    && created == 1 && paid == section.AmmoPerHour && ReferenceEquals(target, DecoyControl.GroundTarget),
                "refusal=" + refusal + " created=" + created + " paid=" + paid);
            check("Decoy placement: swarms inside the radius target the ground bait, not the carrier squad",
                ReferenceEquals(target, DecoyControl.GroundTarget) && !ReferenceEquals(target, squad)
                    && DecoyControl.TargetFor(new Vector3(200f, 0f, 200f), DecoyControl.Position, section) == null,
                "ground target remains distinct from the selected squad");

            DecoyControl.Stop("manual", 101f, section);
            check("Decoy placement: cancellation releases the native ground target",
                !DecoyControl.Active && DecoyControl.GroundTarget == null && destroyed == 1,
                "active=" + DecoyControl.Active + " destroyed=" + destroyed);

            int beforeOutside = created;
            string outside = DecoyPatches.TryStartAt(squad, "p0", new Vector3(101f, 0f, 0f),
                section, 102f, 100f, amount => { paid += amount; return true; });
            check("Decoy placement: coordinates outside RawBound are rejected before target creation or payment",
                outside != null && created == beforeOutside && paid == section.AmmoPerHour,
                "refusal=" + outside + " created=" + created + " paid=" + paid);

            string noAmmo = DecoyPatches.TryStartAt(squad, "p0", anywhereOnMap, section, 103f,
                0f, amount => false);
            check("Decoy placement: a failed resource charge destroys the provisional target",
                noAmmo != null && !DecoyControl.Active && destroyed == 2 && DecoyControl.GroundTarget == null,
                "refusal=" + noAmmo + " destroyed=" + destroyed);
        }
        finally
        {
            DecoyControl.Reset();
            assignments.Clear();
            foreach (var pair in oldAssignments) assignments[pair.Key] = pair.Value;
            foreach (var pair in controlState) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in oldPatchState) pair.Key.SetValue(null, pair.Value);
            MapEssentials.Map.RawBound = oldBound;
        }
    }

    private static FieldInfo Field(Type type, string name)
    { return type.GetField(name, Hidden); }
}
