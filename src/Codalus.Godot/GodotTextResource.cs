using System.Collections.Immutable;

namespace Codalus.Godot;

/// <summary>A <c>key = value</c> line under a tag of a text scene or resource.</summary>
public sealed record GodotProperty(string Name, GodotValue Value, int Line);

/// <summary><c>[ext_resource type="…" uid="uid://…" path="res://…" id="…"]</c>: a file the scene or resource uses.</summary>
public sealed record GodotExtResource(string Id, string Type, string Path, string? Uid, int Line);

/// <summary><c>[sub_resource type="…" id="…"]</c> and its properties: a resource saved inside the file.</summary>
public sealed record GodotSubResource(string Id, string Type, ImmutableArray<GodotProperty> Properties, int Line);

/// <summary>
/// <c>[node name="…" type="…" parent="…" instance=ExtResource("…") groups=[…]]</c> and its properties. The scene's
/// root has no <see cref="Parent"/>; a node with neither <see cref="Type"/> nor <see cref="InstanceId"/> is a node of an
/// instanced or inherited scene that this one changes.
/// </summary>
public sealed record GodotNodeEntry(
    string Name,
    string? Type,
    string? Parent,
    string? InstanceId,
    string? InstancePlaceholder,
    string? Owner,
    int? Index,
    ImmutableArray<string> Groups,
    ImmutableArray<GodotProperty> Properties,
    int Line)
{
    /// <summary>The value of a property (the last one of that name).</summary>
    public GodotValue? Property(string name)
    {
        for (var i = Properties.Length - 1; i >= 0; i--)
        {
            if (Properties[i].Name == name)
            {
                return Properties[i].Value;
            }
        }

        return null;
    }

    /// <summary>Whether the node sets <c>script</c> (to a script, or to null, which removes an inherited one).</summary>
    public bool SetsScript => Properties.Any(p => p.Name == "script");

    /// <summary>Its <c>script = ExtResource("id")</c>'s id; null when it has none or a built-in one.</summary>
    public string? ScriptId => (Property("script") as GodotConstruct)?.ExtResourceId;

    /// <summary>Its <c>unique_name_in_owner = true</c>: reachable as <c>%Name</c> in the scene.</summary>
    public bool? UniqueNameInOwner => Property("unique_name_in_owner")?.AsBool;
}

/// <summary><c>[connection signal="…" from="…" to="…" method="…"]</c>: a signal connected in the scene.</summary>
public sealed record GodotConnection(string Signal, string From, string To, string Method, long Flags, int Line);

/// <summary>The two kinds of Godot text files: <c>[gd_scene]</c> (<c>.tscn</c>) and <c>[gd_resource]</c> (<c>.tres</c>).</summary>
public enum GodotTextResourceKind
{
    Scene,
    Resource,
}

/// <summary>
/// A text scene (<c>.tscn</c>) or resource (<c>.tres</c>), read as Godot's <c>ResourceLoaderText</c>
/// (<c>scene/resources/resource_format_text.cpp</c>, Godot 4.8) reads it: the header tag, external and internal
/// resources, then the nodes, connections and editable instances of a scene or the <c>[resource]</c> of a resource.
/// Values stay as written (<see cref="GodotValue"/>). A file that stops parsing keeps what came before the error.
/// </summary>
public sealed class GodotTextResource
{
    private GodotTextResource()
    {
    }

    public GodotTextResourceKind Kind { get; private set; }

    /// <summary><c>format</c>: 3 for Godot 4 (4 since 4.3 for files that need it).</summary>
    public int? Format { get; private set; }

    /// <summary><c>load_steps</c>, written by Godot before 4.4.</summary>
    public int? LoadSteps { get; private set; }

    /// <summary>The file's own <c>uid</c>.</summary>
    public string? Uid { get; private set; }

    /// <summary>A resource's <c>type</c> (<c>Theme</c>, <c>Resource</c>…); null for a scene.</summary>
    public string? ResourceType { get; private set; }

    /// <summary>A resource's <c>script_class</c>: the class of its script.</summary>
    public string? ScriptClass { get; private set; }

    public ImmutableArray<GodotExtResource> ExtResources { get; private set; } = [];

    public ImmutableArray<GodotSubResource> SubResources { get; private set; } = [];

    public ImmutableArray<GodotNodeEntry> Nodes { get; private set; } = [];

    public ImmutableArray<GodotConnection> Connections { get; private set; } = [];

    /// <summary><c>[editable path="…"]</c>: instanced nodes whose children the scene may change.</summary>
    public ImmutableArray<string> Editables { get; private set; } = [];

    /// <summary>A resource's <c>[resource]</c> properties.</summary>
    public ImmutableArray<GodotProperty> ResourceProperties { get; private set; } = [];

    /// <summary>Where reading stopped, with Godot's message; null for a file that reads whole.</summary>
    public GodotTextError? Error { get; private set; }

    public GodotExtResource? ExtResource(string? id) => id is null ? null : ExtResources.FirstOrDefault(e => e.Id == id);

    /// <summary>Reads the whole file.</summary>
    public static GodotTextResource Parse(string text) => Read(text, headerOnly: false);

    /// <summary>Reads only the header tag (<see cref="Kind"/>, <see cref="Uid"/>, <see cref="ResourceType"/>): enough for a large resource's uid.</summary>
    public static GodotTextResource ParseHeader(string text) => Read(text, headerOnly: true);

    private static GodotTextResource Read(string text, bool headerOnly)
    {
        var result = new GodotTextResource();
        var ext = ImmutableArray.CreateBuilder<GodotExtResource>();
        var sub = ImmutableArray.CreateBuilder<GodotSubResource>();
        var nodes = ImmutableArray.CreateBuilder<GodotNodeEntry>();
        var connections = ImmutableArray.CreateBuilder<GodotConnection>();
        var editables = ImmutableArray.CreateBuilder<string>();
        var reader = new VariantText(text);

        // The tag the properties that follow belong to, and its properties so far.
        GodotTag? open = null;
        var properties = ImmutableArray.CreateBuilder<GodotProperty>();
        void Close()
        {
            if (open is not { } tag)
            {
                return;
            }

            var props = properties.ToImmutable();
            properties.Clear();
            switch (tag.Name)
            {
                case "sub_resource":
                    sub.Add(new GodotSubResource(tag["id"]?.AsString ?? string.Empty, tag["type"]?.AsString ?? string.Empty, props, tag.Line));
                    break;
                case "node":
                    nodes.Add(new GodotNodeEntry(
                        tag["name"]?.AsString ?? string.Empty,
                        tag["type"]?.AsString,
                        tag["parent"]?.AsString,
                        (tag["instance"] as GodotConstruct)?.ExtResourceId,
                        tag["instance_placeholder"]?.AsString,
                        tag["owner"]?.AsString,
                        tag["index"]?.AsInteger is { } index ? (int)index : null,
                        tag["groups"] is GodotArray groups ? [.. groups.Items.Select(g => g.AsString).OfType<string>()] : [],
                        props,
                        tag.Line));
                    break;
                case "resource":
                    result.ResourceProperties = props;
                    break;
            }

            open = null;
        }

        try
        {
            var header = reader.NextEntry(simpleTags: false);
            if (header.Tag is not { } first)
            {
                throw new GodotFormatException("Expected '['", reader.Line);
            }

            if (first.Name == "gd_scene")
            {
                result.Kind = GodotTextResourceKind.Scene;
            }
            else if (first.Name == "gd_resource")
            {
                result.Kind = GodotTextResourceKind.Resource;
                result.ResourceType = first["type"]?.AsString ?? throw new GodotFormatException("Missing 'type' field in 'gd_resource' tag", first.Line);
                result.ScriptClass = first["script_class"]?.AsString;
            }
            else
            {
                throw new GodotFormatException($"Unrecognized file type '{first.Name}'", first.Line);
            }

            result.Format = first["format"]?.AsInteger is { } format ? (int)format : null;
            result.LoadSteps = first["load_steps"]?.AsInteger is { } steps ? (int)steps : null;
            result.Uid = first["uid"]?.AsString;
            if (headerOnly)
            {
                return result;
            }

            while (true)
            {
                var entry = reader.NextEntry(simpleTags: false);
                if (entry.IsEof)
                {
                    break;
                }

                if (entry.Key is { } key)
                {
                    if (open is not null)
                    {
                        properties.Add(new GodotProperty(key, entry.Value!, entry.Line));
                    }

                    continue;
                }

                Close();
                var tag = entry.Tag!;
                switch (tag.Name)
                {
                    case "ext_resource":
                        ext.Add(new GodotExtResource(
                            tag["id"]?.AsString ?? throw new GodotFormatException("Missing 'id' in external resource tag", tag.Line),
                            tag["type"]?.AsString ?? throw new GodotFormatException("Missing 'type' in external resource tag", tag.Line),
                            tag["path"]?.AsString ?? throw new GodotFormatException("Missing 'path' in external resource tag", tag.Line),
                            tag["uid"]?.AsString,
                            tag.Line));
                        break;
                    case "node" when tag["name"] is null:
                        // Since 4.8; before, a nameless node loaded with an empty name.
                        throw new GodotFormatException("Missing 'name' field from node tag", tag.Line);
                    case "sub_resource" or "node" or "resource":
                        open = tag;
                        break;
                    case "connection":
                    {
                        // Checked in Godot's order: from, to, signal, method.
                        var from = tag["from"]?.AsString ?? throw new GodotFormatException("Missing 'from' field from connection tag", tag.Line);
                        var to = tag["to"]?.AsString ?? throw new GodotFormatException("Missing 'to' field from connection tag", tag.Line);
                        var signal = tag["signal"]?.AsString ?? throw new GodotFormatException("Missing 'signal' field from connection tag", tag.Line);
                        var method = tag["method"]?.AsString ?? throw new GodotFormatException("Missing 'method' field from connection tag", tag.Line);
                        connections.Add(new GodotConnection(signal, from, to, method, tag["flags"]?.AsInteger ?? 0, tag.Line));
                        break;
                    }

                    case "editable":
                        editables.Add(tag["path"]?.AsString ?? throw new GodotFormatException("Missing 'path' field from editable tag", tag.Line));
                        break;
                    default:
                        throw new GodotFormatException($"Unknown tag '{tag.Name}' in file", tag.Line);
                }
            }

            Close();
        }
        catch (GodotFormatException ex)
        {
            Close();
            result.Error = ex.ToError();
        }

        result.ExtResources = ext.ToImmutable();
        result.SubResources = sub.ToImmutable();
        result.Nodes = nodes.ToImmutable();
        result.Connections = connections.ToImmutable();
        result.Editables = editables.ToImmutable();
        return result;
    }
}
