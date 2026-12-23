using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Plugin.Services;
using GatheringLogHelper.Integration;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace GatheringLogHelper.Tests;

// Optional offline check. No GBR methods, property accessors or constructors are invoked.
internal static class GbrCompatibilityTests
{
    private const string Auto = "GatherBuddy.AutoGather.AutoGather";
    private const string ListType = "GatherBuddy.AutoGather.Lists.AutoGatherList";
    private const string Nav = "GatherBuddy.Plugin.VNavmesh/";

    private sealed class PluginContext(string directory, string api) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            // Keep ITargetManager and IGameObject identical to the host types checked by GLH.
            if (name.Name == "Dalamud") return typeof(ITargetManager).Assembly;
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

        void Inspect(string test, string? member = null, Action<ModuleDefinition>? change = null,
            string? missingRecovery = null, string? missingNavex = null)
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
                if (member == null ? report.Issue != null || report.CheckedMembers != 106
                                   : report.Issue?.Contains(member, StringComparison.Ordinal) != true)
                    throw new InvalidOperationException($"{test}: expected {member ?? "106 valid members"}, " +
                        $"got {report.CheckedMembers} checks, {report.Issue ?? "no issue"}");
                if (member == null && (missingRecovery == null ? report.RecoveryIssue != null :
                    report.RecoveryIssue?.Contains(missingRecovery, StringComparison.Ordinal) != true))
                    throw new InvalidOperationException($"{test}: unexpected recovery check: {report.RecoveryIssue}");
                if (member == null && (missingNavex == null ? report.NavexIssue != null :
                    report.NavexIssue?.Contains(missingNavex, StringComparison.Ordinal) != true))
                    throw new InvalidOperationException($"{test}: unexpected Navex check: {report.NavexIssue}");
            }
            finally { context.Unload(); }
        }

        Inspect("installed build");
        Inspect("rebuilt", change: m => m.Mvid = Guid.NewGuid());
        Inspect("new version", change: m =>
        {
            m.Assembly.Name.Version = new Version(7, 6, 0, 0);
            m.Mvid = Guid.NewGuid();
        });
        Inspect("missing setter", "DoGathering", m =>
        {
            var option = m.GetType(Auto + "Config").Properties.Single(p => p.Name == "DoGathering");
            _ = option.GetMethod; // Materialize both accessors before editing Cecil's lazy property.
            option.SetMethod = null;
        });
        Inspect("static became instance", "Targets", m =>
        {
            var property = m.GetType("GatherBuddy.Dalamud").Properties.Single(p => p.Name == "Targets");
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
            m.GetType("GatherBuddy.AutoGather.Lists.AutoGatherListsManager").Methods.Add(extra);
            extra.Body.GetILProcessor().Emit(OpCodes.Ret);
        });
        Inspect("return type", "GetTotalCount", m =>
            m.GetType("GatherBuddy.AutoGather.Extensions.GatherableExtensions").Methods
                .Single(x => x.Name == "GetTotalCount").ReturnType = m.TypeSystem.UInt32);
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
            m.GetType("GatherBuddy.AutoGather.Movement.OverrideMovement").Fields
                .Single(x => x.Name == "DesiredPosition").IsInitOnly = true, missingRecovery: "DesiredPosition");
        Inspect("optional path generation guard removed", change: m =>
            m.GetType(Auto).Properties.Single(x => x.Name == "IsPathGenerating").Name = "Replaced",
            missingRecovery: "IsPathGenerating");
        Inspect("destination required by both extensions", change: m =>
            m.GetType(Auto).Properties.Single(x => x.Name == "CurrentDestination").Name = "Replaced",
            missingRecovery: "CurrentDestination", missingNavex: "CurrentDestination");
        foreach (var setting in new[] { "LandingDistance", "MoveWhileMounting" })
            Inspect($"Navex cannot override {setting}", change: m =>
            {
                var option = m.GetType(Auto + "Config").Properties.Single(p => p.Name == setting);
                _ = option.GetMethod;
                option.SetMethod = null;
            }, missingNavex: setting);
        Inspect("Navex pathfinder lost cancellation", change: m =>
            m.GetType(Nav + "Nav").Fields.Single(f => f.Name == "PathfindCancelable").FieldType =
                m.GetType(Nav + "Nav").Fields.Single(f => f.Name == "Pathfind").FieldType,
            missingNavex: "PathfindCancelable");
        Inspect("Navex movement changed channel", change: m =>
            m.GetType(Nav + "Path").Fields.Single(f => f.Name == "MoveTo").CustomAttributes.Single()
                .ConstructorArguments[0] = new CustomAttributeArgument(m.TypeSystem.String, "vnavmesh.Path.Move"),
            missingNavex: "MoveTo");
        Inspect("Navex stop now adds a prefix", change: m =>
            m.GetType(Nav + "Path").Fields.Single(f => f.Name == "Stop").CustomAttributes.Single()
                .ConstructorArguments[1] = new CustomAttributeArgument(m.TypeSystem.Boolean, true),
            missingNavex: "Stop");
        Inspect("Navex mesh query lost IPC binding", change: m =>
            m.GetType(Nav + "Query/Mesh").Fields.Single(f => f.Name == "NearestPoint").CustomAttributes.Clear(),
            missingNavex: "NearestPoint");
        Inspect("fresh reload");
        Console.WriteLine($"PASS: GBR metadata and per-assembly cache across {reports.Count} isolated loads.");
    }
}
