using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;

namespace AudioForge.Core.State;

/// <summary>
/// Serializes an ordered chain of <see cref="IAudioNode"/>s — the shape used by
/// RealtimePlayer, OfflineRenderer and offline processing pipelines — into a
/// canonical JSON snapshot and rebuilds it.
///
/// A snapshot captures, per node: the concrete type, its name, and the node's
/// own <see cref="AudioNode.GetState"/> payload (parameters + configuration).
/// Snapshots are the forensic "graph state" artifact: they let an analyst prove
/// exactly which processing was applied and reproduce it bit-for-bit.
///
/// Format (schema 1):
/// <code>
/// { "schema": 1,
///   "nodes": [ { "type": "AudioForge.DSP.TimeStretchNode, ...",
///                "name": "TimeStretch",
///                "state": { ... } }, ... ] }
/// </code>
/// </summary>
public static class ChainSerializer
{
    /// <summary>Snapshot schema version written by <see cref="Serialize"/>.</summary>
    public const int SchemaVersion = 1;

    private static readonly object _catalogGate = new();
    private static Dictionary<string, Type>? _catalog;

    /// <summary>
    /// Serializes a node chain to a JSON snapshot.
    /// </summary>
    public static JsonObject Serialize(IReadOnlyList<IAudioNode> nodes)
    {
        if (nodes is null) throw new ArgumentNullException(nameof(nodes));

        var array = new JsonArray();
        foreach (var node in nodes)
        {
            var entry = new JsonObject
            {
                ["type"] = node.GetType().AssemblyQualifiedName ?? node.GetType().FullName,
                ["name"] = node.Name,
            };
            if (node is AudioNode audioNode)
                entry["state"] = audioNode.GetState();
            array.Add(entry);
        }

        return new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["nodes"] = array,
        };
    }

    /// <summary>Serializes a node chain to a JSON string.</summary>
    public static string SerializeToJson(IReadOnlyList<IAudioNode> nodes)
        => Serialize(nodes).ToJsonString();

    /// <summary>
    /// Rebuilds a node chain from a snapshot produced by <see cref="Serialize"/>.
    /// Nodes are constructed with <paramref name="sampleRate"/>/
    /// <paramref name="channels"/> and their saved state is applied via
    /// <see cref="AudioNode.SetState"/>. Callers must still invoke
    /// <see cref="IAudioNode.Prepare"/> before processing.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when a node type cannot be resolved or constructed.
    /// </exception>
    public static List<IAudioNode> Deserialize(JsonObject snapshot, int sampleRate, int channels)
    {
        if (snapshot is null) throw new ArgumentNullException(nameof(snapshot));
        if (snapshot["nodes"] is not JsonArray nodes)
            throw new InvalidOperationException("Snapshot has no 'nodes' array.");

        var result = new List<IAudioNode>(nodes.Count);
        foreach (var item in nodes)
        {
            if (item is not JsonObject entry) continue;
            string? typeName = entry["type"]?.GetValue<string>();
            if (string.IsNullOrEmpty(typeName))
                throw new InvalidOperationException("Snapshot node entry is missing 'type'.");

            var type = ResolveType(typeName)
                ?? throw new InvalidOperationException($"Cannot resolve node type '{typeName}'.");

            var node = CreateNode(type, sampleRate, channels, entry["name"]?.GetValue<string>())
                ?? throw new InvalidOperationException($"Cannot construct node type '{typeName}'.");

            if (node is AudioNode audioNode && entry["state"] is JsonObject state)
                audioNode.SetState(state);

            result.Add(node);
        }
        return result;
    }

    /// <summary>Rebuilds a node chain from a JSON string snapshot.</summary>
    public static List<IAudioNode> Deserialize(string json, int sampleRate, int channels)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json) as JsonObject
            ?? throw new InvalidOperationException("Snapshot is not a JSON object.");
        return Deserialize(node, sampleRate, channels);
    }

    // ---------------- type resolution ----------------

    /// <summary>
    /// Resolves a node type. Accepts an assembly-qualified name, a full name
    /// (<c>Namespace.Type</c>), or a short type name when unambiguous. The
    /// catalog is built lazily by scanning loaded assemblies for concrete
    /// <see cref="AudioNode"/> subclasses.
    /// </summary>
    public static Type? ResolveType(string name)
    {
        // Fast path: assembly-qualified or namespace-qualified lookup.
        var direct = Type.GetType(name);
        if (direct is not null) return direct;

        var catalog = GetCatalog();
        if (catalog.TryGetValue(name, out var exact)) return exact;

        // Short-name fallback: unique match only.
        Type? found = null;
        foreach (var kv in catalog)
        {
            var shortName = kv.Key[(kv.Key.LastIndexOf('.') + 1)..];
            if (string.Equals(shortName, name, StringComparison.Ordinal) ||
                string.Equals(kv.Key, name, StringComparison.Ordinal))
            {
                if (found is not null && found != kv.Value) return null; // ambiguous
                found = kv.Value;
            }
        }
        return found;
    }

    private static Dictionary<string, Type> GetCatalog()
    {
        lock (_catalogGate)
        {
            if (_catalog is not null) return _catalog;

            var map = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t is not null).Cast<Type>().ToArray(); }
                catch { continue; }

                foreach (var t in types)
                {
                    if (t is null || t.IsAbstract || !typeof(IAudioNode).IsAssignableFrom(t)) continue;
                    if (t.FullName is null) continue;
                    map[t.FullName!] = t;
                    if (t.AssemblyQualifiedName is not null && !map.ContainsKey(t.AssemblyQualifiedName))
                        map[t.AssemblyQualifiedName] = t;
                }
            }
            _catalog = map;
            return map;
        }
    }

    // ---------------- construction ----------------

    /// <summary>
    /// Constructs a node, feeding constructor parameters positionally:
    /// integer parameters receive sampleRate then channels (in declaration
    /// order), a string parameter receives the node name, and any other
    /// parameter must have a default value.
    /// </summary>
    private static AudioNode? CreateNode(Type type, int sampleRate, int channels, string? name)
    {
        if (!typeof(AudioNode).IsAssignableFrom(type)) return null;

        var ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length);

        foreach (var ctor in ctors)
        {
            var ps = ctor.GetParameters();
            var args = new object?[ps.Length];
            int ints = 0;
            bool ok = true;

            for (int i = 0; i < ps.Length && ok; i++)
            {
                var p = ps[i];
                if (p.ParameterType == typeof(int))
                {
                    args[i] = ints++ == 0 ? sampleRate : channels;
                }
                else if (p.ParameterType == typeof(string))
                {
                    args[i] = name ?? type.Name;
                }
                else if (p.HasDefaultValue)
                {
                    args[i] = p.DefaultValue;
                }
                else
                {
                    ok = false;
                }
            }

            if (!ok) continue;

            try { return (AudioNode?)ctor.Invoke(args); }
            catch { /* try next ctor */ }
        }
        return null;
    }
}
