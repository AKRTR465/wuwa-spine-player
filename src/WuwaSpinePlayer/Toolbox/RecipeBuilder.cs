using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaSpinePlayer;

/// <summary>
/// Port of spine_4.1/recipe/parse_prefab.py (Kuro PrefabAsset blob parser +
/// build_recipe) with the extras_walk fields of enrich_recipes.py (sprite
/// "color", UITextureActor "texture", UITextActor "text"/"fontSize") inlined
/// into each output layer. Produces the same recipe JSON as the Python
/// pipeline (golden-verified via `WuwaCgToolbox recipe-test`).
///
/// Input: FModel "Save Properties (.json)" export of a PrefabAsset package —
/// a JSON list of export objects; the one with Type == "PrefabAsset" carries
/// Properties with the index tables and the binary blobs (JSON number arrays)
/// ActorsSerializeData[].ActorPropertyData / RootComponentPropertyData and
/// ComponentsSerializeData[].PropertyData. Binary format: see FORMAT.md.
///
/// The parse tree is built directly out of Newtonsoft JToken so the shape
/// mirrors the Python dicts one-to-one; only the extracted recipe fields ever
/// reach the output.
/// </summary>
internal static class RecipeBuilder
{
    // ------------------------------------------------------------------
    // public API
    // ------------------------------------------------------------------

    /// <summary>Read a FModel-exported prefab JSON file, return recipe JSON text.</summary>
    public static string BuildFromFile(string exportJsonPath)
        => BuildFromDocument(JToken.Parse(File.ReadAllText(exportJsonPath)));

    /// <summary>Same, from an in-memory export list (JArray of export objects).</summary>
    public static string BuildFromDocument(JToken exportsDoc)
    {
        var model = DecodePrefab(exportsDoc);
        if (model.Errors.Count > 0)
        {
            Console.Error.WriteLine("DECODE WARNINGS:");
            foreach (var e in model.Errors) Console.Error.WriteLine("  - " + e);
        }
        return BuildRecipe(model).ToString(Formatting.Indented) + "\n";
    }

    // ------------------------------------------------------------------
    // prefab model (decode_prefab)
    // ------------------------------------------------------------------

    private sealed class ActorModel
    {
        public long ParentFileID;
        public long HierarchyIndex;
        public bool IsActive;
        public string Class = "";
        public string RootComponentClass = "";
        public JObject ActorProps = new();   // ActorPropertyData blob
        public JObject Props = new();        // RootComponentPropertyData blob
        public readonly List<ActorModel> Children = new();
        public readonly List<ComponentModel> Components = new();
    }

    private sealed class ComponentModel
    {
        public long FileID;
        public long OuterFileID;
        public string Name = "";
        public string Class = "";
        public JObject Props = new();
    }

    private sealed class Model
    {
        public string Name = "";
        public string Package = "";
        public readonly List<ActorModel> Roots = new();
        public readonly List<string> Errors = new();
    }

    private static Model DecodePrefab(JToken doc)
    {
        var obj = (doc as JArray)?.FirstOrDefault(o => o["Type"]?.Value<string>() == "PrefabAsset")
                  ?? throw new InvalidOperationException("no PrefabAsset object in export document");
        var p = obj["Properties"] ?? throw new InvalidOperationException("PrefabAsset has no Properties");

        var fnames = ((JArray?)p["ReferenceFNames"] ?? new JArray())
            .Select(t => t.Value<string>() ?? "").ToList();
        var assets = (JArray?)p["ReferenceAssets"] ?? new JArray();
        var softrefs = (JArray?)p["SoftReferenceData"] ?? new JArray();
        var classes = ((JArray?)p["ReferenceClasses"] ?? new JArray())
            .Select(c => c["ObjectName"]?.Value<string>() ?? "").ToList();

        // "Class'UISpineActor'" -> UISpineActor
        string ClassName(long idx)
        {
            if (idx >= 0 && idx < classes.Count)
            {
                var n = classes[(int)idx];
                if (n.Contains('\'')) return n.Split('\'')[^2];
                return n;
            }
            return $"<class#{idx}>";
        }

        var model = new Model
        {
            Name = obj["Name"]?.Value<string>() ?? "",
            Package = obj["Package"]?.Value<string>() ?? "",
        };

        JObject DecodeBlob(JToken data)
        {
            var arr = (JArray)data;
            var bytes = new byte[arr.Count];
            for (int i = 0; i < arr.Count; i++) bytes[i] = (byte)arr[i]!.Value<long>();
            var r = new Reader(bytes, fnames, assets, softrefs);
            var props = r.ReadProperties(bytes.Length);
            model.Errors.AddRange(r.Errors);
            return props;
        }

        var actors = new List<ActorModel>();
        var actorById = new Dictionary<long, ActorModel>();
        foreach (var a in (JArray)p["ActorsSerializeData"]!)
        {
            var fileID = a["FileID"]!.Value<long>();
            var actor = new ActorModel
            {
                ParentFileID = a["ParentActorFileID"]!.Value<long>(),
                HierarchyIndex = a["HierarchyIndex"]?.Value<long>() ?? 0,
                IsActive = a["IsActive"]?.Value<bool>() ?? true,
                Class = ClassName(a["ClassIndex"]!.Value<long>()),
                RootComponentClass = ClassName(a["RootClassIndex"]!.Value<long>()),
                ActorProps = DecodeBlob(a["ActorPropertyData"]!),
                Props = DecodeBlob(a["RootComponentPropertyData"]!),
            };
            // Python dict assignment: overwrite keeps the original position
            if (actorById.TryGetValue(fileID, out var old)) actors[actors.IndexOf(old)] = actor;
            else actors.Add(actor);
            actorById[fileID] = actor;
        }

        var components = new List<ComponentModel>();
        var compById = new Dictionary<long, ComponentModel>();
        foreach (var c in (JArray)p["ComponentsSerializeData"]!)
        {
            var fileID = c["FileID"]!.Value<long>();
            var comp = new ComponentModel
            {
                FileID = fileID,
                OuterFileID = c["OuterFileID"]!.Value<long>(),
                Name = c["Name"]?.Value<string>() ?? "",
                Class = ClassName(c["ClassIndex"]!.Value<long>()),
                Props = DecodeBlob(c["PropertyData"]!),
            };
            if (compById.TryGetValue(fileID, out var oldC)) components[components.IndexOf(oldC)] = comp;
            else components.Add(comp);
            compById[fileID] = comp;
        }

        // attach components to their actor
        foreach (var c in components)
            if (actorById.TryGetValue(c.OuterFileID, out var owner))
                owner.Components.Add(c);

        // tree
        foreach (var a in actors)
        {
            if (a.ParentFileID == 0 || !actorById.TryGetValue(a.ParentFileID, out var parent))
                model.Roots.Add(a);
            else
                parent.Children.Add(a);
        }
        // OrderBy is a stable sort, matching Python's list.sort
        foreach (var a in actors)
        {
            var sorted = a.Children.OrderBy(ch => ch.HierarchyIndex).ToList();
            a.Children.Clear();
            a.Children.AddRange(sorted);
        }
        var sortedRoots = model.Roots.OrderBy(r => r.HierarchyIndex).ToList();
        model.Roots.Clear();
        model.Roots.AddRange(sortedRoots);
        return model;
    }

    // ------------------------------------------------------------------
    // binary reader (Reader in parse_prefab.py)
    // ------------------------------------------------------------------

    private sealed class ParseError : Exception
    {
        public ParseError(string message) : base(message) { }
    }

    private sealed class Reader
    {
        private readonly byte[] b;
        private int o;
        private readonly List<string> fnames;
        private readonly JArray assets;
        private readonly JArray softrefs;
        public readonly List<string> Errors = new();

        public Reader(byte[] buf, List<string> fnames, JArray assets, JArray softrefs)
        {
            b = buf;
            this.fnames = fnames;
            this.assets = assets;
            this.softrefs = softrefs;
        }

        // -- primitives: scalar reads throw past end (like struct.error) ----
        private void Require(int n)
        {
            if (o + n > b.Length) throw new ParseError($"read of {n} bytes past end at 0x{o:x}");
        }

        private byte U8() { Require(1); return b[o++]; }
        private ushort U16() { Require(2); var v = BitConverter.ToUInt16(b, o); o += 2; return v; }
        private int I32() { Require(4); var v = BitConverter.ToInt32(b, o); o += 4; return v; }
        private uint U32() { Require(4); var v = BitConverter.ToUInt32(b, o); o += 4; return v; }
        // Python struct.unpack('<f') yields the exact float32 value as a double
        private double F32() { Require(4); var v = BitConverter.ToSingle(b, o); o += 4; return v; }

        private ushort PeekU16(int at)
        {
            if (at < 0 || at + 2 > b.Length) throw new ParseError($"peek u16 past end at 0x{at:x}");
            return BitConverter.ToUInt16(b, at);
        }

        private int PeekI32(int at)
        {
            if (at < 0 || at + 4 > b.Length) throw new ParseError($"peek i32 past end at 0x{at:x}");
            return BitConverter.ToInt32(b, at);
        }

        // Python slice semantics: the data is clamped to the buffer, but the
        // cursor still advances by the full requested length.
        private byte[] Slice(long len)
        {
            var n = (int)Math.Max(0, Math.Min(len, b.Length - (long)o));
            var r = new byte[n];
            Array.Copy(b, o, r, 0, n);
            o = (int)Math.Max(0, Math.Min(int.MaxValue, (long)o + len));
            return r;
        }

        // clamped copy that does not move the cursor
        private byte[] RawAt(long start, long len)
        {
            if (start < 0 || start >= b.Length || len <= 0) return Array.Empty<byte>();
            var n = (int)Math.Min(len, b.Length - start);
            var r = new byte[n];
            Array.Copy(b, start, r, 0, n);
            return r;
        }

        private string FString()
        {
            var n = I32();
            if (n == 0) return "";
            if (n < 0)
            {
                var data = Slice(-(long)n * 2);
                return Encoding.Unicode.GetString(data, 0, Math.Max(0, data.Length - 2));
            }
            var d = Slice(n);
            return Encoding.UTF8.GetString(d, 0, Math.Max(0, d.Length - 1));
        }

        // -- table lookups --------------------------------------------------
        private string Fname(int idx) => idx >= 0 && idx < fnames.Count ? fnames[idx] : $"<fname#{idx}>";

        private JObject AssetRef(int idx)
        {
            if (idx >= 0 && idx < assets.Count)
            {
                var a = assets[idx];
                return new JObject
                {
                    ["asset"] = Mv(a["ObjectPath"]),
                    ["assetName"] = Mv(a["ObjectName"]),
                };
            }
            return new JObject { ["asset"] = $"<asset#{idx}>" };
        }

        private JObject SoftRef(int idx)
        {
            if (idx >= 0 && idx < softrefs.Count)
                return new JObject { ["softAsset"] = Mv(softrefs[idx]["AssetPathName"]) };
            return new JObject { ["softAsset"] = $"<soft#{idx}>" };
        }

        // -- object reference payload ---------------------------------------
        private JToken? ReadObjRef()
        {
            var tag = U8();
            return tag switch
            {
                // tag 0: null ref; declared size may exceed the 1 tag byte
                // (stale buffer residue) -- caller resyncs to payload_end
                0 => null,
                1 => SoftRef(U16()),
                2 => AssetRef(U16()),
                4 => new JObject { ["fileID"] = (long)U32() },
                _ => new JObject { ["objRefTag"] = (int)tag },
            };
        }

        private static JObject GuidObj(byte[] raw)
        {
            if (raw.Length != 16) throw new ParseError($"guid needs 16 bytes, got {raw.Length}");
            return new JObject
            {
                ["__struct"] = "Guid",
                ["guid"] = $"{BitConverter.ToUInt32(raw, 0):X8}-{BitConverter.ToUInt16(raw, 4):X4}-{BitConverter.ToUInt16(raw, 6):X4}-" +
                           $"{raw[8]:X2}{raw[9]:X2}-{string.Concat(raw.Skip(10).Select(x => x.ToString("X2")))}",
            };
        }

        private JArray Rgba() => new((int)U8(), (int)U8(), (int)U8(), (int)U8());

        // -- structs ---------------------------------------------------------
        private JObject ReadStruct(string structType, int payloadEnd, int depth)
        {
            var size = payloadEnd - o;
            if (structType == "Guid" && size == 16) return GuidObj(Slice(16));
            if (structType == "Vector" && size == 12)
                return new JObject { ["__struct"] = "Vector", ["v"] = new JArray(F32(), F32(), F32()) };
            if ((structType == "Vector2D" || structType == "Vector2f") && size == 8)
                return new JObject { ["__struct"] = "Vector2D", ["v"] = new JArray(F32(), F32()) };
            if (structType == "Rotator" && size == 12)
                return new JObject { ["__struct"] = "Rotator", ["v"] = new JArray(F32(), F32(), F32()) };
            if (structType == "Color" && size == 4)
                return new JObject { ["__struct"] = "Color", ["rgba"] = Rgba() };
            if (structType == "color" && size == 4)
                // Kuro custom struct, same RGBA layout as Color
                return new JObject { ["__struct"] = "color", ["rgba"] = Rgba() };
            if (structType == "LinearColor" && size == 16)
                return new JObject { ["__struct"] = "LinearColor", ["v"] = new JArray(F32(), F32(), F32(), F32()) };
            if (structType == "SoftObjectPath")
                return new JObject { ["__struct"] = "SoftObjectPath", ["path"] = Fname(U16()), ["sub"] = FString() };
            // default: tagged record stream terminated by None
            var props = ReadProperties(payloadEnd, depth + 1);
            var merged = new JObject { ["__struct"] = structType };
            foreach (var prop in props.Properties()) merged[prop.Name] = Mv(prop.Value);
            return merged;
        }

        // -- map/array/set elements ------------------------------------------
        private static string? ForcedElemStruct(string? name, string? slot) =>
            (name, slot) switch
            {
                ("LevelSequenceBindings", "key") => "SoftObjectPath",
                ("BindingsMap", "key") => "Guid",
                _ => null,
            };

        private JToken? ReadElem(string typeName, int end, int depth, string? name, string? slot)
        {
            switch (typeName)
            {
                case "StrProperty": return FString();
                case "NameProperty": return Fname(U16());
                case "IntProperty": return I32();
                case "UInt32Property": return (long)U32();
                case "FloatProperty": return F32();
                case "BoolProperty": return U8() != 0;
                case "EnumProperty": return Fname(U16());
                case "ObjectProperty":
                case "SoftObjectProperty": return ReadObjRef();
                case "StructProperty": return ReadAnonStruct(end, depth, name, slot);
                default: throw new ParseError($"unknown element type {typeName} at 0x{o:x}");
            }
        }

        private JObject ReadAnonStruct(int end, int depth, string? name, string? slot)
        {
            var start = o;
            var remaining = end - start;
            var forced = ForcedElemStruct(name, slot);
            if (forced == "Guid" && remaining >= 16) return GuidObj(Slice(16));
            if (forced == "SoftObjectPath")
                return new JObject { ["__struct"] = "SoftObjectPath", ["path"] = Fname(U16()), ["sub"] = FString() };
            // heuristic: tagged record stream (name idx valid, type ends with Property)
            if (remaining >= 4)
            {
                var nameIdx = PeekU16(start);
                var typeIdx = PeekU16(start + 2);
                var tname = typeIdx < fnames.Count ? fnames[typeIdx] : "";
                if (nameIdx < fnames.Count && tname.EndsWith("Property") && fnames[nameIdx] != "None")
                {
                    var props = ReadProperties(end, depth + 1);
                    var merged = new JObject { ["__struct"] = "?" };
                    foreach (var prop in props.Properties()) merged[prop.Name] = Mv(prop.Value);
                    return merged;
                }
            }
            // heuristic: SoftObjectPath (u16 path fname idx + fstring subpath)
            if (remaining >= 6)
            {
                var idx = PeekU16(start);
                if (idx < fnames.Count && (fnames[idx].StartsWith("/") || fnames[idx].StartsWith("Client/")))
                {
                    var strlen = PeekI32(start + 2);
                    if (strlen >= 0 && strlen <= remaining - 6)
                        return new JObject { ["__struct"] = "SoftObjectPath", ["path"] = Fname(U16()), ["sub"] = FString() };
                }
            }
            if (remaining == 16) return GuidObj(Slice(16));
            return new JObject { ["__struct"] = "?", ["raw"] = Hex(Slice(end - o)) };
        }

        // -- tagged property records ------------------------------------------
        public JObject ReadProperties(int end, int depth = 0)
        {
            var props = new JObject();
            while (o < end)
            {
                var name = Fname(U16());
                if (name == "None") return props;
                var typeName = Fname(U16());
                var size = I32();
                _ = I32(); // array idx
                var boolVal = 0;
                string? enumType = null, structType = null, innerType = null, keyType = null, valType = null;
                JToken? value;
                int payloadEnd;
                try
                {
                    if (typeName == "BoolProperty") boolVal = U8();
                    else if (typeName is "EnumProperty" or "ByteProperty") enumType = Fname(U16());
                    else if (typeName == "StructProperty") { structType = Fname(U16()); o += 16; } // struct guid
                    else if (typeName is "ArrayProperty" or "SetProperty") innerType = Fname(U16());
                    else if (typeName == "MapProperty") { keyType = Fname(U16()); valType = Fname(U16()); }
                    if (U8() != 0) o += 16; // has_guid
                    payloadEnd = o + size;
                    value = ReadPayload(typeName, size, payloadEnd, depth, boolVal, enumType,
                        structType, innerType, keyType, valType, name);
                }
                catch (Exception e) when (e is ParseError or IndexOutOfRangeException
                    or ArgumentOutOfRangeException or OverflowException)
                {
                    Errors.Add($"{name} ({typeName}) at 0x{o:x}: {e.Message}");
                    payloadEnd = o + size;
                    value = new JObject
                    {
                        ["__parseError"] = e.Message,
                        ["raw"] = Hex(Slice(payloadEnd - o)),
                    };
                }
                if (o != payloadEnd)
                {
                    Errors.Add($"{name} ({typeName}): consumed {o - (payloadEnd - size)} of {size} bytes");
                    value = new JObject
                    {
                        ["__sizeMismatch"] = true,
                        ["value"] = Mv(value),
                        ["raw"] = Hex(RawAt(payloadEnd - size, size)),
                    };
                    o = payloadEnd;
                }
                props[name] = value;
            }
            return props;
        }

        private JToken? ReadPayload(string typeName, int size, int payloadEnd, int depth,
            int boolVal, string? enumType, string? structType,
            string? innerType, string? keyType, string? valType, string name)
        {
            switch (typeName)
            {
                case "BoolProperty": return boolVal != 0;
                case "IntProperty": return I32();
                case "UInt32Property": return (long)U32();
                case "FloatProperty": return F32();
                case "StrProperty": return FString();
                case "NameProperty": return Fname(U16());
                case "ObjectProperty":
                case "SoftObjectProperty":
                {
                    var v = ReadObjRef();
                    if (o < payloadEnd && (v == null || v is JObject jo && jo["objRefTag"] != null))
                        // null (tag 0) or unknown-tag ref with stale declared size:
                        // trailing bytes are buffer reuse residue, skip silently
                        o = payloadEnd;
                    return v;
                }
                case "EnumProperty":
                    return new JObject { ["enum"] = Fname(U16()), ["enumType"] = Mv(enumType == null ? null : new JValue(enumType)) };
                case "StructProperty":
                    return ReadStruct(structType!, payloadEnd, depth);
                case "MapProperty":
                {
                    _ = I32(); // removed count
                    var count = I32();
                    var entries = new JObject();
                    for (var i = 0; i < count; i++)
                    {
                        var k = ReadElem(keyType!, payloadEnd, depth + 1, name, "key");
                        var v = ReadElem(valType!, payloadEnd, depth + 1, name, "value");
                        entries[ElemKey(k)] = Mv(v);
                    }
                    return entries;
                }
                case "ArrayProperty":
                case "SetProperty":
                {
                    if (typeName == "SetProperty") _ = I32(); // removed count
                    var count = I32();
                    var items = new JArray();
                    for (var i = 0; i < count; i++)
                        items.Add(Mv(ReadElem(innerType!, payloadEnd, depth + 1, name, "elem")));
                    // count=0 with bytes left over: stale-buffer residue, skip silently
                    if (count == 0 && o < payloadEnd) o = payloadEnd;
                    return items;
                }
                default:
                    // unknown: keep raw (note: ByteProperty intentionally lands here,
                    // matching parse_prefab.py)
                    return new JObject
                    {
                        ["__unknownType"] = typeName,
                        ["raw"] = Hex(Slice(payloadEnd - o)),
                    };
            }
        }

        private static string ElemKey(JToken? k)
        {
            if (k is JObject jo)
            {
                if (jo["path"] is { } p) return p.Value<string>() ?? "";
                if (jo["guid"] is { } g) return g.Value<string>() ?? "";
                return SortedJson(jo);
            }
            return k switch
            {
                null => "None",
                JValue v => v.Type switch
                {
                    JTokenType.Null => "None",
                    JTokenType.Boolean => v.Value<bool>() ? "True" : "False",
                    JTokenType.Integer => v.Value<long>().ToString(CultureInfo.InvariantCulture),
                    JTokenType.Float => v.Value<double>().ToString("R", CultureInfo.InvariantCulture),
                    _ => v.Value<string>() ?? v.ToString(),
                },
                _ => k.ToString(Formatting.None),
            };
        }

        private static string SortedJson(JObject jo)
            => "{" + string.Join(", ", jo.Properties().OrderBy(pr => pr.Name, StringComparer.Ordinal)
                .Select(pr => JsonConvert.SerializeObject(pr.Name) + ": " + pr.Value.ToString(Formatting.None))) + "}";
    }

    // ------------------------------------------------------------------
    // recipe extraction (build_recipe + extras_walk inlined)
    // ------------------------------------------------------------------

    private static readonly (string Prop, string Mode)[] BlendMapProps =
    {
        ("NormalBlendMaterials", "normal"),
        ("AdditiveBlendMaterials", "additive"),
        ("MultiplyBlendMaterials", "multiply"),
        ("ScreenBlendMaterials", "screen"),
    };

    private static readonly HashSet<string> StandardMats = new()
    { "LGUI_Standard", "LGUI_Standard_RectClip", "LGUI_Standard_TextureClip" };

    private static JObject BuildRecipe(Model model)
    {
        var recipe = new JObject
        {
            ["prefab"] = model.Name,
            ["path"] = model.Package,
            ["rootSize"] = JValue.CreateNull(),
            ["layers"] = new JArray(),
            ["levelSequences"] = new JObject(),
        };
        var layers = (JArray)recipe["layers"]!;
        var drawIndex = 0;

        void Walk(ActorModel actor, JToken? parentName, double[] parentPos, double[] parentScale)
        {
            var props = actor.Props;
            var w = props["widget"] as JObject;
            // Python `or`: empty string / 0 / null all fall through
            var name = PyOr(props["displayName"], actor.ActorProps["displayName"]);

            var loc = Vec(props, "RelativeLocation") ?? new[] { 0.0, 0.0, 0.0 };
            var scale = Vec(props, "RelativeScale3D") ?? new[] { 1.0, 1.0, 1.0 };
            var worldPos = new[]
            {
                parentPos[0] + loc[0] * parentScale[0],
                parentPos[1] + loc[1] * parentScale[1],
            };
            var worldScale = new[] { parentScale[0] * scale[0], parentScale[1] * scale[1] };

            // spine data from attached SpineSkeletonAnimationComponent
            JToken? skel = null, atlas = null, animation = null;
            foreach (var comp in actor.Components)
            {
                if (comp.Class != "SpineSkeletonAnimationComponent") continue;
                var cp = comp.Props;
                var s = cp["SkeletonData"];
                if (PyTruth(s)) skel = AssetPkgPath(s) is { } sp ? new JValue(sp) : null;
                var at = cp["Atlas"];
                if (PyTruth(at)) atlas = AssetPkgPath(at) is { } ap ? new JValue(ap) : null;
                if (PyTruth(cp["PreviewAnimation"])) animation = cp["PreviewAnimation"];
            }
            if (skel == null && props["CurrSkeletonData"] is JObject curr)
                skel = AssetPkgPath(curr) is { } cs ? new JValue(cs) : null;
            if (props["PreviewAnimation"] is JValue pv && pv.Type == JTokenType.String)
                animation = pv;

            // non-default (non LGUI_Standard) material in a blend slot => that blend mode
            var blend = "normal";
            foreach (var (prop, mode) in BlendMapProps)
            {
                if (props[prop] is not JObject m) continue;
                if (m["ELGUICanvasClipType::None"] is not JObject clipNone) continue;
                var matName = clipNone["assetName"]?.Value<string>() ?? "";
                var baseName = matName.Contains('\'') ? matName.Split('\'')[^2] : matName;
                if (baseName.Length > 0 && !StandardMats.Contains(baseName)) { blend = mode; break; }
            }

            // LevelSequences map on this actor's root component (Start/Close etc.)
            var layerSeqs = new JObject();
            if (props["LevelSequences"] is JObject seqs)
                foreach (var kv in seqs)
                    if (kv.Value is JObject val && val["LevelSequence"] is JObject seq && PyTruth(seq["path"]))
                        layerSeqs[kv.Key.ToLowerInvariant()] = Mv(seq["path"]);

            var layer = new JObject
            {
                ["name"] = Mv(name),
                ["actorClass"] = actor.Class,
                ["rootComponentClass"] = actor.RootComponentClass,
                ["isActive"] = actor.IsActive,
                ["parentName"] = Mv(parentName),
                ["depth"] = Mv(w?["depth"]),
                ["drawOrder"] = drawIndex,
                ["localPos"] = new JArray(loc[0], loc[1]),
                ["localScale"] = new JArray(scale[0], scale[1]),
                ["worldPos"] = new JArray(worldPos[0], worldPos[1]),
                ["worldScale"] = new JArray(worldScale[0], worldScale[1]),
                ["size"] = new JArray(Mv(w?["width"]), Mv(w?["height"])),
                ["pivot"] = Pivot(w),
                ["anchors"] = new JObject
                {
                    ["h"] = EnumShort(w?["anchorHAlign"]),
                    ["v"] = EnumShort(w?["anchorVAlign"]),
                    ["offsets"] = new JArray(Mv(w?["stretchLeft"]), Mv(w?["stretchTop"]),
                        Mv(w?["stretchRight"]), Mv(w?["stretchBottom"])),
                    ["anchorOffsetX"] = Mv(w?["anchorOffsetX"]),
                    ["anchorOffsetY"] = Mv(w?["anchorOffsetY"]),
                },
                ["skel"] = Mv(skel),
                ["atlas"] = Mv(atlas),
                ["animation"] = Mv(animation),
                ["loop"] = true,
                ["blend"] = blend,
                ["alpha"] = AlphaOf(props),
            };
            if (layerSeqs.Count > 0) layer["levelSequences"] = layerSeqs;

            // extras_walk fields from enrich_recipes.py, merged into the layer
            if (props["Color"] is JObject color && color["rgba"] is JArray rgba && rgba.Count >= 3)
                layer["color"] = new JArray(Mv(rgba[0]), Mv(rgba[1]), Mv(rgba[2]));

            if (actor.Class == "UITextureActor")
            {
                if (AssetPkgPath(props["texture"]) is { Length: > 0 } tex) layer["texture"] = tex;
            }
            else if (actor.Class == "UITextActor")
            {
                if (props["text"] is JValue tv && tv.Type == JTokenType.String)
                    layer["text"] = tv.Value<string>();
                // Python `or` chain: 0 / missing falls through
                var fs = PyOr(PyOr(props["RenderFontSize"], props["LayoutFontSize"]), props["size"]);
                if (fs is JValue fv && fv.Type is JTokenType.Integer or JTokenType.Float or JTokenType.Boolean)
                    layer["fontSize"] = Mv(fs);
            }

            layers.Add(layer);
            drawIndex++;
            foreach (var child in actor.Children)
                Walk(child, name, worldPos, worldScale);
        }

        foreach (var root in model.Roots)
            Walk(root, null, new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 });

        // recipe-level start/close sequences come from the root layer
        if (layers.Count > 0)
        {
            var rootLayer = (JObject)layers[0]!;
            var size = (JArray)rootLayer["size"]!;
            if (PyTruth(size[0]) && PyTruth(size[1]))
                recipe["rootSize"] = new JObject { ["w"] = Mv(size[0]), ["h"] = Mv(size[1]) };
            recipe["levelSequences"] = rootLayer["levelSequences"] is JObject ls
                ? (JObject)ls.DeepClone()
                : new JObject();
        }
        return recipe;
    }

    // -- extraction helpers -------------------------------------------------

    private static double[]? Vec(JObject props, string name)
        => props[name] is JObject d && d["v"] is JArray arr
            ? arr.Select(t => (double)t!).ToArray()
            : null;

    private static JToken Pivot(JObject? w)
        => w?["pivot"] is JObject d && d["v"] is JArray v ? Mv(v) : JValue.CreateNull();

    private static JToken EnumShort(JToken? v)
    {
        if (v is JObject d && d["enum"] is JToken e)
        {
            var s = e.Value<string>() ?? "";
            return new JValue(s.Split(new[] { "::" }, StringSplitOptions.None)[^1]);
        }
        return JValue.CreateNull();
    }

    /// <summary>'Client/Content/.../cidai.1' / '/Game/...' -> package path.</summary>
    private static string? AssetPkgPath(JToken? r)
    {
        if (r is not JObject d) return null;
        var path = PyOr(d["asset"], d["softAsset"]);
        if (!PyTruth(path)) return null;
        var s = path is JValue jv && jv.Type == JTokenType.String ? jv.Value<string>()! : path!.ToString();
        if (s.StartsWith("/Game/"))
        {
            s = "Client/Content" + s["/Game".Length..]; // keep the leading '/'
            return s.Split('.')[0];
        }
        // strip extension only when the last path segment contains a dot
        if (s[(s.LastIndexOf('/') + 1)..].Contains('.'))
            s = s[..s.LastIndexOf('.')];
        return s;
    }

    private static double AlphaOf(JObject props)
    {
        var a = props["Alpha"];
        // Python isinstance(a, (int, float)) also accepts bool
        if (a is JValue jv)
        {
            if (jv.Type is JTokenType.Integer or JTokenType.Float) return jv.Value<double>();
            if (jv.Type == JTokenType.Boolean) return jv.Value<bool>() ? 1.0 : 0.0;
        }
        if (props["Color"] is JObject color && color["rgba"] is JArray rgba && rgba.Count >= 4)
            // Python round(..., 6) is round-half-even
            return Math.Round(rgba[3]!.Value<int>() / 255.0, 6, MidpointRounding.ToEven);
        return 1.0;
    }

    // -- Python-semantics helpers --------------------------------------------

    /// <summary>Python truthiness for our JSON-shaped values.</summary>
    private static bool PyTruth(JToken? t) => t switch
    {
        null => false,
        JValue v => v.Type switch
        {
            JTokenType.Null or JTokenType.Undefined => false,
            JTokenType.Boolean => v.Value<bool>(),
            JTokenType.Integer => v.Value<long>() != 0,
            JTokenType.Float => v.Value<double>() != 0,
            JTokenType.String => (v.Value<string>()?.Length ?? 0) > 0,
            _ => true,
        },
        JArray arr => arr.Count > 0,
        JObject obj => obj.Count > 0,
        _ => true,
    };

    /// <summary>Python `a or b`.</summary>
    private static JToken? PyOr(JToken? a, JToken? b) => PyTruth(a) ? a : b;

    /// <summary>Re-home a token (null -> JSON null; parented tokens are cloned).</summary>
    private static JToken Mv(JToken? t)
        => t == null ? JValue.CreateNull() : t.Parent == null ? t : (JToken)t.DeepClone();

    private static string Hex(byte[] bytes) => string.Concat(bytes.Select(x => x.ToString("x2")));
}
