using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Game.ClientState.Objects.Types;
using GatheringLogHelper.Integration;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace GatheringLogHelper.Tests;

// Optional offline check. No GBR methods, property accessors or constructors are invoked.
internal static class GbrCompatibilityTests
{
    private const string Auto = "GatherBuddy.AutoGather.AutoGather";
    private const string ListType = "GatherBuddy.AutoGather.Lists.AutoGatherList";
    private const string ListManager = "GatherBuddy.AutoGather.Lists.AutoGatherListsManager";
    private const string Nav = "GatherBuddy.Plugin.VNavmesh";

    private sealed class PluginContext(string directory, string api) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            // MarkVisited must take the host's exact IGameObject type.
            if (name.Name == "Dalamud") return typeof(IGameObject).Assembly;
            var local = Path.Combine(directory, name.Name + ".dll");
            if (File.Exists(local)) return LoadFromAssemblyPath(local);
            var shared = Path.Combine(api, name.Name + ".dll");
            if (!File.Exists(shared)) return null;
            return Default.Assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name))
                ?? Default.LoadFromAssemblyPath(shared);
        }
    }

    internal static void Run(string directory, string api)
    {
        directory = Path.GetFullPath(directory);
        api = Path.GetFullPath(api);
        var original = File.ReadAllBytes(Path.Combine(directory, "GatherBuddyReborn.dll"));
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(directory);
        resolver.AddSearchDirectory(api);
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        var reports = new HashSet<object>(ReferenceEqualityComparer.Instance);

        // Locate the live subscribers and steering type by structure, independently of version.
        using var installedImage = new MemoryStream(original, writable: false);
        using var installed = ModuleDefinition.ReadModule(installedImage);
        var movement = installed.GetType("GatherBuddy.AutoGather.Movement.AdvancedUnstuck").Fields
            .Single(f => f.Name == "_movementController").FieldType.FullName;
        bool raw = installed.GetType(Nav + "/Raw") != null;
        var subscribers = raw ? Nav + "/Raw/" : Nav + "/";

        FieldDefinition Subscriber(ModuleDefinition m, string group, string name) =>
            m.GetType(subscribers + group).Fields.Single(f => f.Name == name);

        static MethodDefinition TotalCount(ModuleDefinition m) =>
            m.GetType("GatherBuddy.AutoGather.Extensions.GatherableExtensions").Methods
                .Single(x => x.Name == "GetTotalCount" && x.Parameters.Count == 1);

        void Inspect(string test, string? member = null, Action<ModuleDefinition>? change = null,
            string? missingRecovery = null, string? missingNavex = null, string? missingLanding = null,
            bool? crystalRoute = null, bool? vnavLanding = null)
        {
            using var image = new MemoryStream();
            if (change == null) image.Write(original);
            else
            {
                // Always start from pristine bytes. Incompatible variants deliberately
                // retain the original version and MVID to catch identity-only caches.
                using var source = new MemoryStream(original, writable: false);
                using var module = ModuleDefinition.ReadModule(source, new ReaderParameters { AssemblyResolver = resolver });
                change(module);
                module.Write(image);
            }
            image.Position = 0;
            var context = new PluginContext(directory, api);
            try
            {
                var assembly = context.LoadFromStream(image);
                var report = GbrCompatibility.Check(assembly);
                if (!reports.Add(report) || !ReferenceEquals(report, GbrCompatibility.Check(assembly)))
                    throw new InvalidOperationException($"{test}: cache must be scoped to one Assembly instance");
                if (member == null ? report.Issue != null || report.CheckedMembers != 105
                                   : report.Issue?.Contains(member, StringComparison.Ordinal) != true)
                    throw new InvalidOperationException($"{test}: expected {member ?? "105 valid members"}, " +
                        $"got {report.CheckedMembers} checks, {report.Issue ?? "no issue"}");
                if (member == null && (missingRecovery == null ? report.RecoveryIssue != null :
                    report.RecoveryIssue?.Contains(missingRecovery, StringComparison.Ordinal) != true))
                    throw new InvalidOperationException($"{test}: unexpected recovery check: {report.RecoveryIssue}");
                if (member == null && (missingNavex == null ? report.NavexIssue != null :
                    report.NavexIssue?.Contains(missingNavex, StringComparison.Ordinal) != true))
                    throw new InvalidOperationException($"{test}: unexpected Navex check: {report.NavexIssue}");
                if (member == null && (missingLanding == null ? report.LandingIssue != null :
                    report.LandingIssue?.Contains(missingLanding, StringComparison.Ordinal) != true))
                    throw new InvalidOperationException($"{test}: unexpected landing check: {report.LandingIssue}");
                if (crystalRoute is bool expected &&
                    (GatherBuddyBridge.NavigationControl.CrystalNavigationMethod(assembly.GetType(Auto, true)!) != null) != expected)
                    throw new InvalidOperationException($"{test}: expected optional crystal routing support = {expected}");
                if (vnavLanding is bool combined && VnavLanding.Supports(assembly.GetType(Auto, true)!) != combined)
                    throw new InvalidOperationException($"{test}: expected vnavmesh landing support = {combined}");
            }
            finally { context.Unload(); }
        }

        Inspect("installed build", crystalRoute: true, vnavLanding: installed.Assembly.Name.Version == new Version(7, 5, 8, 1501));
        Inspect("changed navigation state disables only combined vnavmesh landing", change: m =>
            m.GetType(Auto).Fields.Single(f => f.Name == "_navState").CustomAttributes.Clear(), vnavLanding: false);
        Inspect("changed crystal navigation signature affects only that fallback", change: m =>
            m.GetType(Auto).Methods.Single(x => x.Name == "Navigate").Parameters[1].ParameterType = m.TypeSystem.Int32,
            crystalRoute: false);
        Inspect("rebuilt", change: m => m.Mvid = Guid.NewGuid());
        Inspect("new version", change: m =>
        {
            m.Assembly.Name.Version = new Version(7, 6, 0, 0);
            m.Mvid = Guid.NewGuid();
        }, vnavLanding: false);
        Inspect("missing setter", "DoGathering", m =>
        {
            var option = m.GetType(Auto + "Config").Properties.Single(p => p.Name == "DoGathering");
            _ = option.GetMethod; // Materialize both accessors before editing Cecil's lazy property.
            option.SetMethod = null;
        });
        Inspect("static became instance", "Config", m =>
        {
            var property = m.GetType("GatherBuddy.GatherBuddy").Properties.Single(p => p.Name == "Config");
            property.HasThis = property.GetMethod.HasThis = property.SetMethod.HasThis = true;
            property.GetMethod.IsStatic = property.SetMethod.IsStatic = false;
        });
        Inspect("field type", "VisitedNodes", m =>
            m.GetType(Auto).Fields.Single(f => f.Name == "VisitedNodes").FieldType = m.TypeSystem.Object);
        Inspect("read-only target", "_currentGatherTarget", m =>
            m.GetType(Auto).Fields.Single(f => f.Name == "_currentGatherTarget").IsInitOnly = true);
        Inspect("parameter type", "RemoveAt", m =>
            m.GetType(ListType).Methods.Single(x => x.Name == "RemoveAt").Parameters[0].ParameterType = m.TypeSystem.String);
        Inspect("ambiguous overload", "AddList", m =>
        {
            var extra = new MethodDefinition("AddList", Mono.Cecil.MethodAttributes.Public, m.TypeSystem.Void);
            m.GetType(ListManager).Methods.Add(extra);
            extra.Body.GetILProcessor().Emit(OpCodes.Ret);
        });
        Inspect("unrelated generic folder", "AddList", m =>
        {
            var folder = new GenericInstanceType(m.ImportReference(typeof(List<>)));
            folder.GenericArguments.Add(m.GetType(ListType));
            m.GetType(ListManager).Methods.Single(x => x.Name == "AddList").Parameters[1].ParameterType = folder;
        });
        Inspect("missing single-argument count", "GetTotalCount", m => TotalCount(m).Name = "Replaced");
        Inspect("wrong count parameter", "GetTotalCount", m => TotalCount(m).Parameters[0].ParameterType = m.TypeSystem.Object);
        Inspect("wrong count return type", "GetTotalCount", m => TotalCount(m).ReturnType = m.TypeSystem.UInt32);
        Inspect("cordial is no longer a consumable", "Cordial", m =>
        {
            var cordial = m.GetType("GatherBuddy.AutoGather.ConfigPreset/ConsumablesRec").Properties
                .Single(x => x.Name == "Cordial");
            var action = m.GetType("GatherBuddy.AutoGather.ConfigPreset/ActionConfig");
            cordial.PropertyType = cordial.GetMethod.ReturnType = cordial.SetMethod.Parameters[0].ParameterType = action;
        });
        Inspect("no default constructor", "AutoGatherList", m =>
            m.GetType(ListType).Methods.Single(x => x.Name == ".ctor" && !x.HasParameters)
                .Parameters.Add(new ParameterDefinition(m.TypeSystem.Int32)));
        Inspect("no navigation stop", "StopNavigation", m =>
        {
            var setter = m.GetType(Auto).Properties.Single(p => p.Name == "Enabled").SetMethod;
            var call = setter.Body.Instructions.Single(i => i.OpCode == OpCodes.Call &&
                i.Operand is MethodReference { Name: "StopNavigation" });
            call.OpCode = OpCodes.Pop; // Consume the receiver without making the call.
            call.Operand = null;
        });
        Inspect("unsafe close even with navigation stop", "StopNavigation", m =>
        {
            var auto = m.GetType(Auto);
            var setter = auto.Properties.Single(p => p.Name == "Enabled").SetMethod;
            var call = setter.Body.Instructions.Single(i => i.OpCode == OpCodes.Call &&
                i.Operand is MethodReference { Name: "set_Waiting" });
            call.Operand = auto.Methods.Single(x => x.Name == "CloseGatheringAddons");
        });
        Inspect("optional steering target changed", change: m =>
            m.GetType(movement).Fields
                .Single(x => x.Name == "DesiredPosition").IsInitOnly = true, missingRecovery: "DesiredPosition");
        Inspect("optional path generation guard removed", change: m =>
            m.GetType(Auto).Properties.Single(x => x.Name == "IsPathGenerating").Name = "Replaced",
            missingRecovery: "IsPathGenerating");
        Inspect("destination required by both extensions", change: m =>
            m.GetType(Auto).Properties.Single(x => x.Name == "CurrentDestination").Name = "Replaced",
            missingRecovery: "CurrentDestination", missingNavex: "CurrentDestination");
        foreach (var setting in new[] { "LandingDistance", "MoveWhileMounting", "DisableRandomLandingPositions" })
            Inspect($"cannot override {setting}", change: m =>
            {
                var option = m.GetType(Auto + "Config").Properties.Single(p => p.Name == setting);
                _ = option.GetMethod;
                option.SetMethod = null;
            }, missingNavex: setting == "DisableRandomLandingPositions" ? null : setting,
                missingLanding: setting == "MoveWhileMounting" ? null : setting);
        Inspect("Navex pathfinder lost cancellation", change: m =>
            Subscriber(m, "Nav", "PathfindCancelable").FieldType = Subscriber(m, "Nav", "Pathfind").FieldType,
            missingNavex: "PathfindCancelable");
        Inspect("Navex movement changed channel", change: m =>
            Subscriber(m, "Path", "MoveTo").CustomAttributes.Single()
                .ConstructorArguments[0] = new CustomAttributeArgument(m.TypeSystem.String, "vnavmesh.Path.Move"),
            missingNavex: "MoveTo");
        Inspect("Navex stop now adds a prefix", change: m =>
            Subscriber(m, "Path", "Stop").CustomAttributes.Single()
                .ConstructorArguments[1] = new CustomAttributeArgument(m.TypeSystem.Boolean, true),
            missingNavex: "Stop");
        Inspect("Navex mesh query lost IPC binding", change: m =>
            Subscriber(m, "Query/Mesh", "NearestPoint").CustomAttributes.Clear(),
            missingNavex: "NearestPoint");
        if (raw)
        {
            foreach (var name in new[] { "GetMovementAllowed", "NumWaypoints" })
                Inspect($"Navex lost raw {name} binding", change: m =>
                    Subscriber(m, "Path", name).CustomAttributes.Clear(), missingNavex: name);
            foreach (var name in new[] { "_cachedBackend", "_backendCacheTicks" })
                Inspect($"Navex cannot override {name}", change: m =>
                    m.GetType(Nav).Fields.Single(f => f.Name == name).IsInitOnly = true, missingNavex: name);
        }
        Inspect("fresh reload");
        Console.WriteLine($"PASS: GBR metadata and per-assembly cache across {reports.Count} isolated loads.");
    }
}
