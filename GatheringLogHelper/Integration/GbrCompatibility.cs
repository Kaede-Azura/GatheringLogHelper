using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.Types;

namespace GatheringLogHelper.Integration;

// Inspect metadata only. No plugin constructor, property getter or IPC is called.
// A new load gets a fresh check even if its version and module ID have not changed.
internal static class GbrCompatibility
{
    internal sealed record Report(int CheckedMembers, string? Issue, string? RecoveryIssue = null,
        string? NavexIssue = null, string? LandingIssue = null);

    private static readonly ConditionalWeakTable<Assembly, Report> Reports = new();

    internal static Report Check(Assembly assembly) =>
        Reports.GetValue(assembly, static plugin => new Contract(plugin).Inspect());

    private sealed class Mismatch(string message) : Exception(message);

    private sealed class Contract(Assembly plugin)
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
                                           BindingFlags.Static | BindingFlags.Instance;
        private int count;
        private string inspecting = StartupStatus.PluginName;

        internal Report Inspect()
        {
            try
            {
                Verify();
                // Each extension can be unavailable independently of the core GBR contract.
                var coreCount = count;
                return new(coreCount, null, Optional(VerifyRecovery), Optional(VerifyNavex), Optional(VerifyCustomLanding));
            }
            catch (Mismatch ex) { return new(count, ex.Message); }
            catch (AmbiguousMatchException) { return new(count, $"{inspecting} 存在歧义"); }
            // Transient loader errors escape the weak cache and are retried on the next probe.
        }

        private string? Optional(Action verify)
        {
            try { verify(); return null; }
            catch (Mismatch ex) { return ex.Message; }
            catch (Exception ex) when (ex is AmbiguousMatchException or TypeLoadException or FileNotFoundException
                or CustomAttributeFormatException or BadImageFormatException or MissingMemberException)
            {
                return $"{inspecting} 无法核对";
            }
        }

        private static Type Required(Assembly assembly, string name) =>
            assembly.GetType("GatherBuddy." + name) ?? throw new Mismatch($"缺少类型 {name}");

        private Type Gbr(string name) => Required(plugin, name);

        private PropertyInfo Property(Type owner, string name, Type? expected, bool write = false, bool? shared = false)
        {
            inspecting = $"{owner.Name}.{name}";
            var property = owner.GetProperty(name, Flags);
            if (property?.GetMethod == null || shared != null && property.GetMethod.IsStatic != shared ||
                property.GetIndexParameters().Length != 0 || expected != null && property.PropertyType != expected)
                throw new Mismatch($"{inspecting} 属性缺失或类型、访问方式已改变");
            if (write && property.SetMethod?.IsStatic != property.GetMethod.IsStatic)
                throw new Mismatch($"{inspecting} 无法写入");
            count++;
            return property;
        }

        private FieldInfo Field(Type owner, string name, Type expected, bool shared = false, bool write = false)
        {
            inspecting = $"{owner.Name}.{name}";
            var field = owner.GetField(name, Flags);
            if (field == null || field.FieldType != expected || field.IsStatic != shared ||
                write && (field.IsInitOnly || field.IsLiteral))
                throw new Mismatch($"{inspecting} 字段缺失或类型、访问方式已改变");
            count++;
            return field;
        }

        // The bridge uses name-only GetMethod, so even a new overload must be reported.
        private void Method(Type owner, string name, Type result, bool shared, params Type[] args)
        {
            inspecting = $"{owner.Name}.{name}";
            var method = owner.GetMethod(name, Flags);
            if (method == null || method.IsStatic != shared || method.IsGenericMethod ||
                method.ReturnType != result || !method.GetParameters().Select(p => p.ParameterType).SequenceEqual(args))
                throw new Mismatch($"{inspecting} 方法缺失或签名已改变");
            count++;
        }

        private void VerifyRecovery()
        {
            var auto = Gbr("AutoGather.AutoGather");
            var unstuck = Gbr("AutoGather.Movement.AdvancedUnstuck");
            var movement = plugin.GetType("GatherBuddy.AutoGather.Helpers.OverrideMovement")
                ?? Gbr("AutoGather.Movement.OverrideMovement");
            Property(Gbr("AutoGather.AutoGatherConfig"), "NavResetThreshold", typeof(float), write: true);
            Property(auto, "Waiting", typeof(bool));
            Property(auto, "IsPathGenerating", typeof(bool));
            // Read supports both the original instance getter and the new static getter.
            Property(auto, "IsPathing", typeof(bool), shared: null);
            Property(auto, "CurrentDestination", typeof(Vector3));
            Field(auto, "_advancedUnstuck", unstuck);
            Method(auto, "StopNavigation", typeof(void), false);
            Property(unstuck, "IsRunning", typeof(bool));
            Method(unstuck, "Force", typeof(void), false);
            Method(unstuck, "Stop", typeof(void), false);
            Field(unstuck, "_movementController", movement);
            Field(movement, "DesiredPosition", typeof(Vector3), write: true);
        }

        private void VerifyCustomLanding()
        {
            var options = Gbr("AutoGather.AutoGatherConfig");
            Property(options, "LandingDistance", typeof(float), write: true);
            Property(options, "DisableRandomLandingPositions", typeof(bool), write: true);
        }

        private void VerifyNavex()
        {
            var auto = Gbr("AutoGather.AutoGather");
            var options = Gbr("AutoGather.AutoGatherConfig");
            Property(auto, "CurrentDestination", typeof(Vector3));
            Method(auto, "StopNavigation", typeof(void), false);
            Property(options, "LandingDistance", typeof(float), write: true);
            Property(options, "MoveWhileMounting", typeof(bool), write: true);

            // GBR binds these delegates by channel name. Read the raw attribute arguments
            // without constructing an attribute or triggering a subscriber's type initializer.
            var ipc = Gbr("Plugin.EzIPCAttribute");
            bool routed = NavexBridge.HasRouter(plugin);
            var subscriberRoot = NavexBridge.SubscriberRoot(routed);
            void Subscriber(string group, string name, Type signature)
            {
                var suffix = group.Replace('.', '+');
                if (routed) Field(Gbr("Plugin.VNavmesh+" + suffix), name, signature, shared: true);
                var owner = plugin.GetType(subscriberRoot + suffix) ?? throw new Mismatch($"缺少导航接口 {group}");
                var field = Field(owner, name, signature, shared: true);
                var attributes = field.GetCustomAttributesData().Where(a => a.AttributeType == ipc).ToArray();
                if (attributes is not [{ ConstructorArguments: [{ Value: string channel }, { Value: false }],
                        NamedArguments.Count: 0 }] || channel != $"vnavmesh.{group}.{name}")
                    throw new Mismatch($"{inspecting} IPC 通道已改变");
            }

            Subscriber("Nav", "IsReady", typeof(Func<bool>));
            Subscriber("Nav", "PathfindCancelable", typeof(Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>));
            Subscriber("Query.Mesh", "NearestPoint", typeof(Func<Vector3, float, float, Vector3?>));
            Subscriber("Query.Mesh", "PointOnFloor", typeof(Func<Vector3, bool, float, Vector3?>));
            Subscriber("Path", "MoveTo", typeof(Action<List<Vector3>, bool>));
            Subscriber("Path", "Stop", typeof(Action));
            Subscriber("Path", "IsRunning", typeof(Func<bool>));
            Subscriber("Path", "ListWaypoints", typeof(Func<List<Vector3>>));
            if (routed)
            {
                Subscriber("Path", "GetMovementAllowed", typeof(Func<bool>));
                Subscriber("Path", "NumWaypoints", typeof(Func<int>));
                var router = Gbr("Plugin.VNavmesh");
                var backend = Gbr("Plugin.VNavmesh+NavBackend");
                Property(router, "ActiveBackend", backend, shared: true);
                Field(router, "_cachedBackend", typeof(int), shared: true, write: true);
                Field(router, "_backendCacheTicks", typeof(long), shared: true, write: true);
                if (!backend.IsEnum || backend.GetEnumUnderlyingType() != typeof(int) ||
                    Enum.GetName(backend, 0) != "None" || Enum.GetName(backend, NavexBridge.VNavmeshBackend) != "VNavmesh" ||
                    Field(router, "BackendCacheTtlMs", typeof(long), shared: true) is not { IsLiteral: true } ttl ||
                    ttl.GetRawConstantValue() is not 1000L)
                    throw new Mismatch("VNavmesh 导航后端或缓存时限已改变");
            }
        }

        private void Verify()
        {
            if (plugin.GetName().Name != StartupStatus.PluginName) throw new Mismatch("程序集名称不符");
            var root = Gbr("GatherBuddy");
            var auto = Gbr("AutoGather.AutoGather");
            var config = Gbr("Config.Configuration");
            var options = Gbr("AutoGather.AutoGatherConfig");
            var collectableConfig = Gbr("Config.CollectableConfig");
            var manager = Gbr("AutoGather.Lists.AutoGatherListsManager");
            var list = Gbr("AutoGather.Lists.AutoGatherList");
            var active = Gbr("AutoGather.Lists.ActiveItemList");
            var target = Gbr("AutoGather.Lists.GatherTarget");
            var ui = Gbr("Gui.Interface");
            var task = Gbr("AutoGather.TaskManager");
            var collectables = Gbr("AutoGather.Collectables.CollectableManager");
            var reader = Gbr("AutoGather.AtkReaders.GatheringReader");
            var masterpiece = Gbr("AutoGather.AtkReaders.GatheringMasterpieceReader");

            // Resolve the data types via this plugin's own reference. Never take a
            // same-named GameData assembly from another Dalamud load context.
            var data = Property(root, "GameData", null, shared: true).PropertyType;
            if (data.FullName != "GatherBuddy.GameData") throw new Mismatch("GatherBuddy.GameData 类型已改变");
            var item = Required(data.Assembly, "Classes.Gatherable");
            var node = Required(data.Assembly, "Classes.GatheringNode");
            var nodeType = Required(data.Assembly, "Enums.NodeType");
            var gatherable = Required(data.Assembly, "Interfaces.IGatherable");
            var location = Required(data.Assembly, "Interfaces.ILocation");
            if (!gatherable.IsAssignableFrom(item) || !location.IsAssignableFrom(node))
                throw new Mismatch("Gatherable 或 GatheringNode 接口已改变");
            if (!nodeType.IsEnum || !target.IsValueType || Nullable.GetUnderlyingType(target) != null)
                throw new Mismatch("NodeType 或 GatherTarget 类型已改变");

            Property(root, "AutoGather", auto, shared: true);
            Property(root, "Config", config, shared: true);
            Property(root, "CollectableManager", collectables, shared: true);
            Field(root, "AutoGatherListsManager", manager);
            Field(root, "Interface", ui);
            Property(config, "AutoGatherConfig", options);
            Property(config, "CollectableConfig", collectableConfig);
            Property(collectableConfig, "AutoTurnInCollectables", typeof(bool), write: true);
            Method(Gbr("Crafting.CraftingGatherBridge"), "GetTemporaryGatherList", list, true);
            foreach (var name in GatherBuddyBridge.DisabledOptions)
                Property(options, name, typeof(bool), write: true);
            Property(options, "UseNavigation", typeof(bool), write: true);

            Property(auto, "AutoStatus", typeof(string));
            var enabled = Property(auto, "Enabled", typeof(bool), write: true);
            Property(auto, "TaskManager", task);
            Field(auto, "_plugin", root);
            Field(auto, "_currentGatherTarget", typeof(Nullable<>).MakeGenericType(target), write: true);
            Field(auto, "_activeItemList", active);
            Field(auto, "VisitedNodes", typeof(List<uint>));
            Property(auto, "GatheringWindowReader", reader);
            Property(auto, "MasterpieceReader", masterpiece);
            Property(collectables, "IsRunning", typeof(bool));
            Property(task, "IsBusy", typeof(bool));
            Method(active, "MarkVisited", typeof(void), false, typeof(IGameObject));
            Property(target, "Item", gatherable);

            if (list.IsAbstract || list.GetConstructor(Type.EmptyTypes) == null)
                throw new Mismatch("AutoGatherList 缺少公开无参构造函数");
            Property(manager, "Lists", typeof(IEnumerable<>).MakeGenericType(list));
            var pair = typeof(ValueTuple<,>).MakeGenericType(gatherable, typeof(uint));
            var pairs = typeof(ReadOnlyCollection<>).MakeGenericType(pair);
            Property(manager, "ActiveItems", pairs);
            Property(manager, "FallbackItems", pairs);
            inspecting = "AutoGatherListsManager.AddList";
            var parameters = manager.GetMethod("AddList", Flags)?.GetParameters();
            if (parameters is not [_, { ParameterType: var folder }] || !folder.IsGenericType ||
                folder.GetGenericTypeDefinition().FullName is not ("ElliLib.Filesystem.FileSystem`1+Folder"
                    or "GatherBuddy.AutoGather.Lists.FileSystem`1+Folder") ||
                folder.IsValueType || !folder.GetGenericArguments().SequenceEqual([list]))
                throw new Mismatch($"{inspecting} 文件夹参数已改变");
            Method(manager, "AddList", typeof(void), false, list, folder);
            Method(manager, "DeleteList", typeof(void), false, list);
            Method(manager, "SetActiveItems", typeof(void), false, typeof(bool));
            Property(list, "Name", typeof(string), write: true);
            Property(list, "Description", typeof(string), write: true);
            Property(list, "Enabled", typeof(bool), write: true);
            Property(list, "Fallback", typeof(bool));
            Property(list, "RemoveCompletedItems", typeof(bool));
            Property(list, "Items", typeof(ReadOnlyCollection<>).MakeGenericType(gatherable));
            Property(list, "PreferredLocations", typeof(ReadOnlyDictionary<,>).MakeGenericType(gatherable, location));
            Method(list, "Add", typeof(bool), false, gatherable, typeof(uint));
            Method(list, "RemoveAt", typeof(void), false, typeof(int));
            Method(list, "SetPreferredLocation", typeof(bool), false, gatherable, location);
            inspecting = "GatherableExtensions.GetTotalCount";
            var totalCount = GatherBuddyBridge.TotalCountMethod(Gbr("AutoGather.Extensions.GatherableExtensions"), gatherable);
            if (totalCount is not { IsGenericMethod: false } || totalCount.ReturnType != typeof(int))
                throw new Mismatch($"{inspecting} 方法缺失或签名已改变");
            count++;

            var preset = Gbr("AutoGather.ConfigPreset");
            var consumables = Gbr("AutoGather.ConfigPreset+ConsumablesRec");
            var action = Gbr("AutoGather.ConfigPreset+ActionConfig");
            var consumable = Gbr("AutoGather.ConfigPreset+ActionConfigConsumable");
            Property(ui, "GatherActionsPresets", typeof(IReadOnlyCollection<>).MakeGenericType(preset));
            Property(preset, "Consumables", consumables);
            Property(preset, "GatherableMinGP", typeof(int), write: true);
            Property(preset, "CollectableMinGP", typeof(int), write: true);
            foreach (var name in GatherBuddyBridge.ConsumableNames)
            {
                var type = Property(consumables, name, null).PropertyType;
                // Newer builds specialize Cordial, but it must still use ActionConfig.Enabled.
                if (type != consumable && (name != "Cordial" || !consumable.IsAssignableFrom(type) ||
                    type.GetProperty("Enabled", Flags)?.DeclaringType != action))
                    throw new Mismatch($"{inspecting} 消耗品类型或开关已改变");
            }
            if (!action.IsAssignableFrom(consumable) ||
                Property(consumable, "Enabled", typeof(bool), write: true).DeclaringType != action)
                throw new Mismatch("ActionConfigConsumable.Enabled 继承关系已改变");

            var ipc = Gbr("Plugin.GatherBuddyIpc");
            Method(ipc, "IsAutoGatherEnabled", typeof(bool), false);
            Method(ipc, "SetAutoGatherEnabled", typeof(void), false, typeof(bool));
            Field(Gbr("Plugin.Lifestream"), "IsBusy", typeof(Func<bool>), shared: true);
            Field(Gbr("Plugin.Lifestream"), "AethernetTeleport", typeof(Func<string, bool>), shared: true);
            Field(Gbr("Plugin.VNavmesh+Nav"), "IsReady", typeof(Func<bool>), shared: true);
            Field(Gbr("Plugin.VNavmesh+Path"), "IsRunning", typeof(Func<bool>), shared: true);
            Field(Gbr("Plugin.VNavmesh+Path"), "Stop", typeof(Action), shared: true);

            Property(data, "Gatherables", typeof(FrozenDictionary<,>).MakeGenericType(typeof(uint), item));
            Property(item, "NodeList", typeof(List<>).MakeGenericType(node));
            Property(item, "ItemId", typeof(uint));
            Property(item, "IsCrystal", typeof(bool));
            Property(item, "IsTreasureMap", typeof(bool));
            Property(node, "Id", typeof(uint));
            Property(node, "WorldPositions", typeof(Dictionary<uint, List<Vector3>>));
            Property(node, "NodeType", nodeType);

            var slot = Gbr("AutoGather.AtkReaders.ItemSlot");
            Field(reader, "ItemSlots", typeof(ImmutableArray<>).MakeGenericType(slot));
            Property(reader, "GatherChancesRaw1", typeof(uint));
            Property(reader, "GatherChancesRaw2", typeof(uint));
            Property(reader, "IntegrityRemaining", typeof(int));
            Property(reader, "IntegrityMax", typeof(int));
            Property(reader, "Touched", typeof(bool));
            Property(reader, "QuickGatheringEnabled", typeof(bool));
            Property(reader, "QuickGatheringInProgress", typeof(bool));
            Property(masterpiece, "IsValid", typeof(bool));
            Property(masterpiece, "ItemId", typeof(uint));
            foreach (var name in new[] { "IntegrityCurrent", "IntegrityMax", "CollectabilityCurrent",
                         "CollectabilityMax", "ScourGain", "MeticulousGain", "BrazenGainMin" })
                Property(masterpiece, name, typeof(int));
            Property(slot, "IsEmpty", typeof(bool));
            Property(slot, "Item", item);
            Property(slot, "IsHidden", typeof(bool));
            Property(slot, "IsCollectable", typeof(bool));
            Property(slot, "GatherChance", typeof(int));
            Property(slot, "RequiresPerception", typeof(bool));
            Property(slot, "Yield", typeof(sbyte));
            Method(slot, "Gather", typeof(void), false);

            if (!GbrParkingCheck.IsSupported(enabled.SetMethod!))
                throw new Mismatch("AutoGather.Enabled 无法核实 StopNavigation 停机逻辑");
        }
    }
}
