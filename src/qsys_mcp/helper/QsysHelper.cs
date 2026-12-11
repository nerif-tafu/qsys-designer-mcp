// qsys-designer-mcp helper: builds and reads .qsys files through Q-SYS Designer's own .NET
// libraries, with no Designer window. The Python server compiles this against the user's
// installed Designer (any version) and runs one command per process:
//
//   qhelper.exe <designer-dir> <request.json> <response.json>
//
// Commands (request "command"): info, probe, build, read, set_values, copy.
// Uses Designer internals that are not a public API; see the README's licensing note.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Reflection;
using Newtonsoft.Json.Linq;

static class QsysHelper
{
    // Main must not touch Newtonsoft types: they load from the Designer folder, and the resolver
    // for that folder is only installed by Q.Init. The JSON work happens in Run().
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 3) { Console.Error.WriteLine("usage: qhelper <designer-dir> <request.json> <response.json>"); return 2; }
        var requestPath = Path.GetFullPath(args[1]);
        var responsePath = Path.GetFullPath(args[2]);
        try { Q.Init(Path.GetFullPath(args[0])); }
        catch (Exception ex)
        {
            while (ex.InnerException != null) ex = ex.InnerException;
            File.WriteAllText(responsePath, "{\"ok\": false, \"error\": \"could not load Designer from " +
                args[0].Replace("\\", "\\\\") + ": " + ex.Message.Replace("\\", "/").Replace("\"", "'") + "\"}");
            return 0;
        }
        Run(requestPath, responsePath);
        return 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Run(string requestPath, string responsePath)
    {
        JObject response;
        try
        {
            var request = JObject.Parse(File.ReadAllText(requestPath));
            response = Dispatch(request);
            response["ok"] = true;
        }
        catch (Exception ex)
        {
            var outer = ex;
            var context = new List<string>();   // what each wrapping exception added (a Step's label), outermost first
            while (ex.InnerException != null)
            {
                if (!(ex is System.Reflection.TargetInvocationException)) context.Add(ex.Message);
                ex = ex.InnerException;
            }
            response = new JObject { { "ok", false }, { "error", ex.GetType().Name + ": " + ex.Message }, { "trace", ex.StackTrace } };
            if (context.Count > 0) response["context"] = new JArray(context);
            var frames = new List<string>();
            for (var e = outer; e != null; e = e.InnerException)
                frames.AddRange((e.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Contains("QSC") || l.Contains("QsysHelper") || l.Contains("Q-Sys")));
            if (frames.Count > 0) response["frames"] = new JArray(frames.Distinct().Take(30));
        }
        File.WriteAllText(responsePath, response.ToString());
    }

    static JObject Dispatch(JObject req)
    {
        switch ((string)req["command"])
        {
            case "info": return Info();
            case "probe": return Probe(req);
            case "build": return Build(req);
            case "read": return Read((string)req["path"]);
            case "set_values": return SetValues(req);
            case "copy": return Copy(req);
            case "edit": return Edit(req);
            default: throw new Exception("unknown command " + req["command"]);
        }
    }

    // ---- shared ---------------------------------------------------------------------
    static readonly string[] AccessModes = { "None", "External", "Script", "All" };

    static object NewDocument(string path, out object manager)
    {
        var fio = Q.T("QSC.QSys.Design.FileIO");
        var doc = Activator.CreateInstance(Q.T("QSC.QSys.Design.Document"), true);
        Q.Call(fio, "InitRoot", doc, path, false);
        var mgrField = Q.T("QSC.QSys.App").GetField("Manager", Q.All);
        manager = mgrField.GetValue(null);
        if (manager == null) { manager = Activator.CreateInstance(Q.T("QSC.QSys.Design.Manager"), true); mgrField.SetValue(null, manager); }
        return doc;
    }

    static void EndOperation(object manager)
    {
        manager.GetType().GetMethods(Q.All).First(m => m.Name == "EndOperation" && m.GetParameters().Length == 0).Invoke(manager, null);
    }

    static void AttachAll(object doc)
    {
        foreach (var page in Q.L(Q.Get(doc, "Pages")))
            foreach (var el in Q.L(Q.Get(page, "AllChildren")))
                if (!(bool)Q.Get(el, "IsAttached")) Q.Call(el, "Attach");
        foreach (var panel in Q.L(Q.Get(doc, "WebPanels")))
            foreach (var pg in Q.L(Q.Get(panel, "Pages")))
                foreach (var el in Q.L(Q.Get(pg, "AllChildren")))
                    if (!(bool)Q.Get(el, "IsAttached")) Q.Call(el, "Attach");
    }

    static void Save(object doc, string path) { Q.Call(Q.T("QSC.QSys.Design.FileIO"), "SaveImp", path, doc); }

    static string DesignerVersion() { return Q.Asm.GetName().Version.ToString(); }

    static List<object> AllComponents(object doc)
    {
        var list = new List<object>();
        foreach (var page in Q.L(Q.Get(doc, "Pages")))
            list.AddRange(Q.L(Q.Get(page, "AllChildren")).Where(k => k.GetType().Name == "Component"));
        return list;
    }

    static string NameOf(object comp)
    {
        var code = Convert.ToString(Q.TryGet(comp, "CodeName"));
        return string.IsNullOrEmpty(code) ? Convert.ToString(Q.Get(comp, "Label")) : code;
    }

    static void SetAccess(object comp, string mode)
    {
        if (Array.IndexOf(AccessModes, mode) < 0) throw new Exception("script_access must be one of " + string.Join(", ", AccessModes));
        var sa = comp.GetType().GetProperty("ScriptAccess", Q.All);
        sa.SetValue(comp, Enum.Parse(sa.PropertyType, mode), null);
    }

    static JArray ControlInfo(object comp)
    {
        var arr = new JArray();
        foreach (var d in Q.Descriptors(comp))
        {
            var id = Q.Cid(d);
            if (string.IsNullOrEmpty(id)) continue;
            var o = new JObject { { "id", id }, { "name", Convert.ToString(Q.TryF(d, "PrettyName")) },
                { "type", Convert.ToString(Q.TryF(d, "ControlType")) }, { "style", Convert.ToString(Q.TryF(d, "VisualStyle")) } };
            var min = Q.TryF(d, "_MinValue"); var max = Q.TryF(d, "_MaxValue");
            if (min != null) o["min"] = Convert.ToDouble(min);
            if (max != null) o["max"] = Convert.ToDouble(max);
            if ((bool)(Q.TryF(d, "IsReadonly") ?? false)) o["readonly"] = true;
            arr.Add(o);
        }
        return arr;
    }

    static object Descriptor(object comp, string controlId)
    {
        return Q.Descriptors(comp).FirstOrDefault(d => Q.Cid(d) == controlId);
    }

    static JArray PinInfo(object comp)
    {
        var arr = new JArray();
        foreach (var dir in new[] { "Input", "Output" })
        {
            int i = 0;
            foreach (var p in Q.Pins(comp, dir))
            {
                var o = new JObject { { "dir", dir == "Input" ? "in" : "out" }, { "index", ++i }, { "name", Q.PinName(p) } };
                var sig = Convert.ToString(Q.TryGet(p, "Label"));
                if (!string.IsNullOrEmpty(sig)) o["signal"] = sig;
                arr.Add(o);
            }
        }
        return arr;
    }

    static JObject Props(object comp)
    {
        var o = new JObject();
        foreach (var t in Q.Props(comp)) o[t.Item1] = t.Item2;
        return o;
    }

    // ---- info / probe -----------------------------------------------------------------
    static JObject Info()
    {
        var doc = NewDocument(Path.Combine(Path.GetTempPath(), "qsys-mcp-probe.qsys"), out _unused);
        var core = Q.Get(doc, "Core");
        var models = Q.L(Q.Get(core, "Models")).Select(m => Convert.ToString(Q.TryGet(m, "Value") ?? Q.TryGet(m, "Model") ?? m)).ToList();
        var coreModelType = core.GetType().GetProperty("CoreModel", Q.All).PropertyType;
        return new JObject {
            { "designer_version", DesignerVersion() },
            { "default_core", Convert.ToString(Q.Get(core, "CoreModelPretty")) },
            { "core_models", new JArray(Enum.GetNames(coreModelType)) },
            { "inventory_types", new JArray(InventoryTypes().Select(t => t.Name)) } };
    }
    static object _unused;

    static IEnumerable<Type> InventoryTypes()
    {
        Type[] types;
        try { types = Q.Asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray(); }
        var baseT = Q.T("QSC.QSys.Design.Inventory.Base");
        return types.Where(t => t.Namespace == "QSC.QSys.Design.Inventory" && !t.IsAbstract && baseT.IsAssignableFrom(t)
            && t.GetConstructor(Type.EmptyTypes) != null).OrderBy(t => t.Name);
    }

    static JObject Probe(JObject req)
    {
        object manager;
        var doc = NewDocument(Path.Combine(Path.GetTempPath(), "qsys-mcp-probe.qsys"), out manager);
        var core = Q.Get(doc, "Core");
        if (req["core_model"] != null) SetCoreModel(core, (string)req["core_model"]);
        if (req["usb_sound_cards"] != null) Q.Set(Q.Get(core, "UsbBridge"), "USBCount", (int)req["usb_sound_cards"]);
        var res = new JObject { { "designer_version", DesignerVersion() }, { "core", Convert.ToString(Q.Get(core, "CoreModelPretty")) } };
        var itemsInfo = new JArray();
        foreach (var inv in (req["inventory"] as JArray ?? new JArray()))
        {
            var item = AddInventory(doc, (JObject)inv);
            var props = new JObject();
            foreach (var pi in item.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!pi.CanWrite || pi.GetIndexParameters().Length > 0) continue;
                var pt = pi.PropertyType;
                if (!(pt.IsPrimitive || pt.IsEnum || pt == typeof(string))) continue;
                object v = null; try { v = pi.GetValue(item, null); } catch { continue; }
                props[pi.Name] = pt.IsEnum ? (JToken)(v + " (" + string.Join("|", Enum.GetNames(pt)) + ")") : JToken.FromObject(v ?? "");
            }
            itemsInfo.Add(new JObject { { "type", item.GetType().Name }, { "name", Convert.ToString(Q.Get(item, "Name")) }, { "settable", props } });
        }
        res["inventory_items"] = itemsInfo;
        var items = new JArray();
        foreach (var owner in new[] { core }.Concat(Q.L(Q.Get(doc, "Inventory")).Where(x => x != core)))
            foreach (var pi in Q.L(Q.TryGet(owner, "PlaceableItems")))
            {
                var name = (string)Q.Get(pi, "Name");
                var o = new JObject { { "item", Convert.ToString(Q.TryGet(owner, "Name")) }, { "placeable", name } };
                try
                {
                    var c = Q.PlaceFromInventory(owner, name);
                    o["class"] = (string)Q.Get(c, "ClassName");
                    o["pins"] = PinInfo(c);
                    if ((bool?)req["controls"] == true) o["controls"] = ControlInfo(c);
                }
                catch (Exception e) { o["error"] = (e.InnerException ?? e).Message; }
                items.Add(o);
            }
        if ((bool?)req["placeables"] != false) res["placeables"] = items;
        var classes = new JArray();
        foreach (JObject spec in (req["classes"] as JArray ?? new JArray()))
        {
            var o = new JObject { { "class", (string)spec["class"] } };
            try
            {
                var c = Q.NewComponent((string)spec["class"]);
                var props = spec["properties"] as JObject;
                if (props != null) foreach (var kv in props) Q.SetProp(c, kv.Key, Scalar(kv.Value));
                Q.Refresh(c);
                o["label"] = (string)Q.Get(c, "Label");
                o["properties"] = Props(c);
                o["pins"] = PinInfo(c);
                o["controls"] = ControlInfo(c);
            }
            catch (Exception e) { o["error"] = (e.InnerException ?? e).Message; }
            classes.Add(o);
        }
        res["classes"] = classes;
        return res;
    }

    static object Scalar(JToken t)
    {
        switch (t.Type)
        {
            case JTokenType.Integer: return (int)t;
            case JTokenType.Float: return (double)t;
            case JTokenType.Boolean: return (bool)t;
            default: return (string)t;
        }
    }

    static void SetCoreModel(object core, string model)
    {
        var p = core.GetType().GetProperty("CoreModel", Q.All);
        var norm = model.Replace(" ", "").ToLowerInvariant();
        var name = Enum.GetNames(p.PropertyType).FirstOrDefault(n => n.ToLowerInvariant() == norm);
        if (name == null) throw new Exception("unknown core model '" + model + "'; known: " + string.Join(", ", Enum.GetNames(p.PropertyType)));
        p.SetValue(core, Enum.Parse(p.PropertyType, name), null);
    }

    static object AddInventory(object doc, JObject spec)
    {
        var typeName = (string)spec["type"];
        var t = InventoryTypes().FirstOrDefault(x => x.Name == typeName);
        if (t == null) throw new Exception("unknown inventory type '" + typeName + "' (see info.inventory_types)");
        var item = Activator.CreateInstance(t, true);
        ((IList)Q.Get(doc, "Inventory")).Add(item);
        if (spec["name"] != null) Q.Set(item, "Name", (string)spec["name"]);
        var set = spec["set"] as JObject;
        if (set != null)
            foreach (var kv in set)
            {
                var p = item.GetType().GetProperty(kv.Key, Q.All);
                if (p == null) throw new Exception(typeName + " has no property " + kv.Key);
                object v = p.PropertyType.IsEnum ? Enum.Parse(p.PropertyType, (string)kv.Value, true) : Convert.ChangeType(Scalar(kv.Value), p.PropertyType);
                p.SetValue(item, v, null);
            }
        return item;
    }

    // ---- build ------------------------------------------------------------------------
    static JObject Build(JObject req)
    {
        var path = Path.GetFullPath((string)req["path"]);
        if (File.Exists(path) && (bool?)req["overwrite"] != true) throw new Exception(path + " exists; refusing to overwrite (overwrite=true replaces it)");
        var spec = (JObject)req["spec"];
        var cache = req["positions"] as JArray ?? new JArray();   // calibrated: [{class, control, min, max, value, position}]
        object manager;
        var doc = NewDocument(path, out manager);
        Q.Call(manager, "StartOperation");
        var core = Q.Get(doc, "Core");
        var warnings = new JArray();
        var valuesOut = new JArray();

        var coreSpec = spec["core"] as JObject;
        if (coreSpec != null)
        {
            if (coreSpec["model"] != null) SetCoreModel(core, (string)coreSpec["model"]);
            if (coreSpec["name"] != null) Q.Set(core, "Name", (string)coreSpec["name"]);
        }
        if (spec["usb_sound_cards"] != null) Q.Set(Q.Get(core, "UsbBridge"), "USBCount", (int)spec["usb_sound_cards"]);
        var inventory = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        inventory[Convert.ToString(Q.Get(core, "Name"))] = core;
        foreach (JObject inv in (spec["inventory"] as JArray ?? new JArray()))
        {
            var item = AddInventory(doc, inv);
            var actual = Convert.ToString(Q.Get(item, "Name"));
            inventory[actual] = item;
            if (inv["name"] != null && (string)inv["name"] != actual)
            {
                inventory[(string)inv["name"]] = item;   // keep the spec's name usable
                warnings.Add("inventory item '" + inv["name"] + "' was renamed by Designer to '" + actual + "'");
            }
        }

        // schematic pages
        var pages = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var pageNames = (spec["pages"] as JArray ?? new JArray("Main")).Select(x => (string)x).ToList();
        var docPages = (IList)Q.Get(doc, "Pages");
        for (int i = 0; i < pageNames.Count; i++)
        {
            object page;
            if (i < docPages.Count) page = docPages[i];
            else
            {
                page = Activator.CreateInstance(docPages[0].GetType(), true);
                docPages.Add(page);
            }
            Q.Set(page, "Title", pageNames[i]);
            if (Q.L(Q.Get(page, "Layers")).Count == 0) throw new Exception("could not create schematic page '" + pageNames[i] + "' (no layer)");
            pages[pageNames[i]] = page;
        }

        // schematic graphics: section headings and group boxes, placed before the blocks so they sit behind them
        int graphicCount = 0;
        foreach (JObject gs in (spec["graphics"] as JArray ?? new JArray()))
        {
            var gpage = (string)gs["page"] ?? pageNames[0];
            if (!pages.ContainsKey(gpage)) throw new Exception("graphic on unknown page '" + gpage + "'");
            AddGraphic(Q.L(Q.Get(pages[gpage], "Layers"))[0], gs, graphicCount);
            graphicCount++;
        }

        // components
        var comps = new Dictionary<string, object>(StringComparer.Ordinal);
        var compPage = new Dictionary<object, string>();
        foreach (JObject cs in (spec["components"] as JArray ?? new JArray()))
        {
            var name = (string)cs["name"];
            if (string.IsNullOrEmpty(name)) throw new Exception("every component needs a name");
            if (comps.ContainsKey(name)) throw new Exception("duplicate component name " + name);
            object c;
            var invSpec = cs["inventory"];
            if (invSpec != null)
            {
                string itemName = invSpec.Type == JTokenType.Object ? (string)invSpec["item"] : null;
                string placeable = invSpec.Type == JTokenType.Object ? (string)invSpec["placeable"] : (string)invSpec;
                object owner = itemName == null ? core : (inventory.ContainsKey(itemName) ? inventory[itemName] : null);
                if (owner == null) throw new Exception(name + ": no inventory item '" + itemName + "'");
                c = Q.PlaceFromInventory(owner, placeable);
            }
            else
            {
                var cls = (string)cs["class"];
                if (cs["plugin_file"] != null) cls = (string)RegisterPlugin(File.ReadAllText((string)cs["plugin_file"]))["class"];
                c = Q.NewComponent(cls);
                var props = cs["properties"] as JObject;
                if (props != null) foreach (var kv in props) Q.SetProp(c, kv.Key, Scalar(kv.Value));
                var tc = cs["text_controller"] as JObject;
                if (tc != null) Q.SetProp(c, "config", TextControllerConfig((JArray)tc["controls"]));
                Q.Refresh(c);
            }
            var pageName = (string)cs["page"] ?? pageNames[0];
            if (!pages.ContainsKey(pageName)) throw new Exception(name + ": no page '" + pageName + "' (declare it in spec.pages)");
            Q.Set(c, "Position", new System.Windows.Point((double?)cs["x"] ?? 0, (double?)cs["y"] ?? 0));
            Q.Call(Q.L(Q.Get(pages[pageName], "Layers"))[0], "AddChild", c);
            Q.Set(c, "CodeName", name);
            Q.Set(c, "UserLabel", (string)cs["label"] ?? name);
            SetAccess(c, (string)cs["script_access"] ?? "None");
            if ((string)Q.Get(c, "CodeName") != name) warnings.Add(name + ": Designer renamed it to " + Q.Get(c, "CodeName"));
            comps[name] = c;
            compPage[c] = pageName;
        }

        // stored values (after all components exist; Lua comes from text_controller.lua)
        foreach (JObject cs in (spec["components"] as JArray ?? new JArray()))
        {
            var c = comps[(string)cs["name"]];
            var tc = cs["text_controller"] as JObject;
            if (tc != null && tc["lua"] != null) StoreString(c, "code", (string)tc["lua"]);
            var values = cs["values"] as JObject;
            if (values == null) continue;
            foreach (var kv in values) valuesOut.Add(StoreValue(c, kv.Key, kv.Value, cache));
        }

        // wires
        int wireCount = 0, signalCount = 0;
        foreach (var w in (spec["wires"] as JArray ?? new JArray()))
        {
            string from, to, signal = null;
            if (w.Type == JTokenType.Array) { from = (string)w[0]; to = (string)w[1]; if (w.Count() > 2) signal = (string)w[2]; }
            else { from = (string)w["from"]; to = (string)w["to"]; signal = (string)w["signal"]; }
            var a = ResolvePin(comps, from, "Output");
            var b = ResolvePin(comps, to, "Input");
            if (Q.F(a, "Domain").ToString() != Q.F(b, "Domain").ToString())
                throw new Exception("wire " + from + " -> " + to + ": pin types differ (" + Q.F(a, "Domain") + " vs " + Q.F(b, "Domain") + ")");
            if (!string.IsNullOrEmpty(signal))
            {
                // a Signal Name: both pins carry the same label and Designer connects them, across pages too
                foreach (var pin in new[] { a, b })
                {
                    var cur = Convert.ToString(Q.Get(pin, "Label"));
                    if (!string.IsNullOrEmpty(cur) && !cur.Equals(signal, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("pin " + (pin == a ? from : to) + " already carries signal '" + cur + "', not '" + signal + "'");
                    Q.Set(pin, "Label", signal);
                }
                signalCount++;
                continue;
            }
            var pa = compPage[Q.F(a, "Provider")]; var pb = compPage[Q.F(b, "Provider")];
            if (pa != pb) throw new Exception("wire " + from + " -> " + to + " crosses pages (" + pa + " / " + pb + "); Q-SYS wires must stay on one page");
            var wire = Activator.CreateInstance(Q.T("QSC.QSys.Design.Wire"), true);
            Q.Set(wire, "PinA", a);
            Q.Set(wire, "PinB", b);
            Q.Call(Q.L(Q.Get(pages[pa], "Layers"))[0], "AddChild", wire);
            wireCount++;
        }

        // UCIs
        int uciElements = 0;
        foreach (JObject us in (spec["ucis"] as JArray ?? new JArray())) uciElements += BuildUci(doc, us, comps);

        EndOperation(manager);
        AttachAll(doc);
        Save(doc, path);
        return new JObject {
            { "path", path }, { "bytes", new FileInfo(path).Length }, { "designer_version", DesignerVersion() },
            { "core", Convert.ToString(Q.Get(core, "CoreModelPretty")) }, { "components", comps.Count }, { "wires", wireCount }, { "signals", signalCount }, { "graphics", graphicCount },
            { "uci_elements", uciElements }, { "values", valuesOut }, { "warnings", warnings } };
    }

    // "NAME.out.3", "NAME.in.2", "NAME.in.Reference" (pin name, case-insensitive)
    static object ResolvePin(Dictionary<string, object> comps, string endpoint, string direction)
    {
        var dirTag = direction == "Input" ? ".in." : ".out.";
        int at = endpoint.LastIndexOf(dirTag, StringComparison.OrdinalIgnoreCase);
        if (at < 0) throw new Exception("wire endpoint '" + endpoint + "' must look like NAME" + dirTag + "N or NAME" + dirTag + "PinName");
        var name = endpoint.Substring(0, at);
        var pinRef = endpoint.Substring(at + dirTag.Length);
        object c;
        if (!comps.TryGetValue(name, out c)) throw new Exception("wire endpoint '" + endpoint + "': no component " + name);
        var pins = Q.Pins(c, direction);
        int n;
        if (int.TryParse(pinRef, out n))
        {
            if (n < 1 || n > pins.Count) throw new Exception(name + " has " + pins.Count + " " + direction.ToLower() + " pins, not " + n);
            return pins[n - 1];
        }
        var byName = pins.Where(p => string.Equals(Q.PinName(p), pinRef, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count != 1)
            throw new Exception(name + " has no single " + direction.ToLower() + " pin named '" + pinRef + "'; pins: " + string.Join(", ", pins.Select(Q.PinName)));
        return byName[0];
    }

    // ---- stored control values --------------------------------------------------------
    // The engine applies a stored control's normalised Position (0..1) when a design starts, not its
    // Value. Positions come from: an explicit "position", the calibration cache (measured on the
    // engine), or a rule. Rules are exact for booleans/integers and for the tapers measured so far;
    // anything else is reported as "assumed" so calibrate_values can confirm it.
    static JObject StoreValue(object comp, string controlId, JToken spec, JArray cache)
    {
        var d = Descriptor(comp, controlId);
        if (d == null) throw new Exception(NameOf(comp) + " has no control " + controlId);
        JToken v = spec; double? explicitPos = null;
        if (spec.Type == JTokenType.Object) { v = spec["value"]; explicitPos = (double?)spec["position"]; }
        var result = new JObject { { "component", NameOf(comp) }, { "class", (string)Q.Get(comp, "ClassName") }, { "control", controlId } };
        if (v.Type == JTokenType.String)
        {
            StoreString(comp, controlId, (string)v);
            result["value"] = v; result["source"] = "string";
            return result;
        }
        double value = v.Type == JTokenType.Boolean ? ((bool)v ? 1 : 0) : (double)v;
        double min = Convert.ToDouble(Q.TryF(d, "_MinValue") ?? 0), max = Convert.ToDouble(Q.TryF(d, "_MaxValue") ?? 1);
        var type = Convert.ToString(Q.TryF(d, "ControlType"));
        var known = KnownRange((string)Q.Get(comp, "ClassName"), controlId);
        if (known != null) { min = known[0]; max = known[1]; }
        if (value < min - 1e-9 || value > max + 1e-9)
        {
            if (known != null) throw new Exception(NameOf(comp) + "." + controlId + "=" + value + " is outside " + min + ".." + max);
            result["warning"] = "outside the descriptor range " + min + ".." + max + " (some I/O controls report a generic range); calibrate to confirm";
            min = Math.Min(min, value); max = Math.Max(max, value);
        }
        var cls = (string)Q.Get(comp, "ClassName");
        var hit = cache.FirstOrDefault(e => (string)e["class"] == cls && (string)e["control"] == controlId &&
            Math.Abs((double)e["min"] - min) < 1e-6 && Math.Abs((double)e["max"] - max) < 1e-6 && Math.Abs((double)e["value"] - value) < 1e-6);
        double pos; string source;
        if (explicitPos.HasValue) { pos = explicitPos.Value; source = "explicit"; }
        else if (hit != null) { pos = (double)hit["position"]; source = "calibrated"; }
        else
        {
            string rule;
            pos = PositionRule((string)Q.Get(comp, "ClassName"), controlId, type, value, min, max, out rule);
            source = rule;
        }
        var cvT = Q.T("QSC.QSys.Design.CachedControlValue");
        object cv = Activator.CreateInstance(cvT);
        cvT.GetField("Value").SetValue(cv, (float)value);
        cvT.GetField("Position").SetValue(cv, (float)pos);
        Q.Call(comp, "UpdateControlValue", controlId, cv);
        result["value"] = value; result["position"] = pos; result["min"] = min; result["max"] = max;
        result["source"] = source;
        return result;
    }

    // Real ranges of controls whose descriptors report a generic range (measured on the engine).
    static double[] KnownRange(string cls, string controlId)
    {
        if (cls.StartsWith("io_card_flex") || cls.StartsWith("io_card_mic") || cls.Contains("mic_line"))
        {
            if (controlId.EndsWith("_preamp_gain")) return new[] { 0.0, 64.0 };
            if (controlId.EndsWith("_sensitivity")) return new[] { -40.0, 24.0 };
        }
        return null;
    }

    static double PositionRule(string cls, string controlId, string type, double v, double min, double max, out string rule)
    {
        if (max <= min) { rule = "exact"; return 0; }
        double lin = (v - min) / (max - min);
        if (type == "Boolean" || type == "Integer" || (min == 0 && max == 1)) { rule = "exact"; return lin; }
        if (cls == "mixer" && controlId.EndsWith("_gain") && controlId.Contains("_output_") && controlId.StartsWith("input_") && max == 10 && Math.Abs(v + 6) < 1e-6)
        { rule = "measured"; return 0.58499997; }
        if (controlId.Contains("frequency") && min > 0)
        { rule = min == 10 && max == 20000 ? "measured-log" : "assumed-log"; return Math.Log10(v / min) / Math.Log10(max / min); }
        if (controlId == "ratio" && min >= 1) { rule = min == 1 && max == 100 ? "measured-log" : "assumed-log"; return Math.Log10(v / min) / Math.Log10(max / min); }
        rule = (cls == "gain" && controlId == "gain") || KnownRange(cls, controlId) != null || (cls == "limiter_peak" && controlId == "threshold_level")
            ? "measured-linear" : "assumed-linear";
        return lin;
    }

    static void StoreString(object comp, string controlId, string text)
    {
        var cvT = Q.T("QSC.QSys.Design.CachedControlValue");
        object cv = Activator.CreateInstance(cvT);
        cvT.GetField("String").SetValue(cv, text);
        Q.Call(comp, "UpdateControlValue", controlId, cv);
    }

    // ---- Text Controller --------------------------------------------------------------
    static string TextControllerConfig(JArray controls)
    {
        var specs = new JArray();
        foreach (JObject c in controls)
        {
            var type = ((string)c["type"] ?? "button").ToLowerInvariant();
            var o = new JObject { { "Name", (string)c["name"] }, { "Count", (double?)c["count"] ?? 1 }, { "PinStyle", (string)c["pins"] ?? "None" } };
            switch (type)
            {
                case "button":
                    o["ControlType"] = "Button"; o["ButtonType"] = Cap((string)c["button_type"] ?? "Toggle");
                    o["ControlUnit"] = "Integer"; o["Min"] = 0; o["Max"] = 1; break;
                case "knob":
                    o["ControlType"] = "Knob"; o["ControlUnit"] = (string)c["unit"] ?? "dB";
                    o["Min"] = (double?)c["min"] ?? 0; o["Max"] = (double?)c["max"] ?? 1; break;
                case "led": case "indicator":
                    o["ControlType"] = "Indicator"; o["IndicatorType"] = Cap((string)c["indicator_type"] ?? "Led"); break;
                case "status_text": case "text_indicator":
                    o["ControlType"] = "Indicator"; o["IndicatorType"] = "Text"; break;
                case "text":
                    o["ControlType"] = "Text"; o["TextType"] = (string)c["text_type"] ?? "TextBox"; break;
                default: throw new Exception("text controller control type must be button, knob, led, status_text or text, not " + type);
            }
            specs.Add(o);
        }
        // Stored as the minimal spec Designer's editor would write. (Round-tripping it through Designer's
        // own DeviceControllerSpecs type adds fields that Designer 10's native reader rejects.)
        return new JObject { { "ControlSpecs", specs } }.ToString(Newtonsoft.Json.Formatting.None);
    }

    static string Cap(string s) { return string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1); }

    // ---- UCI ----------------------------------------------------------------------------
    static int BuildUci(object doc, JObject us, Dictionary<string, object> comps)
    {
        var panel = Activator.CreateInstance(Q.T("QSC.QSys.Design.WebPanels.Panel"), true);
        Q.Set(panel, "Title", (string)us["name"]);
        ((IList)Q.Get(doc, "WebPanels")).Add(panel);
        var pages = (IList)Q.Get(panel, "Pages");
        int count = 0, index = 0;
        foreach (JObject ps in (us["pages"] as JArray ?? new JArray()))
        {
            object page;
            if (index < pages.Count) page = pages[index];
            else
            {
                page = Activator.CreateInstance(Q.T("QSC.QSys.Design.WebPanels.Page"), true);
                try { Q.Set(page, "Panel", panel); } catch { }
                pages.Add(page);
            }
            index++;
            Q.Set(page, "Title", (string)ps["name"]);
            if (ps["color"] != null) Q.Set(page, "Color", Q.C((string)ps["color"]));
            var layer = Q.L(Q.Get(page, "Layers"))[0];
            foreach (JObject es in (ps["elements"] as JArray ?? new JArray()))
            {
                var kind = (string)es["type"] ?? "control";
                object el;
                if (kind == "text") el = UciText(layer, es);
                else if (kind == "control") el = UciControl(layer, es, comps);
                else throw new Exception("UCI element type must be control or text, not " + kind);
                Q.Set(el, "ZOrder", ++count);
            }
        }
        return count;
    }

    static object UciControl(object layer, JObject es, Dictionary<string, object> comps)
    {
        var name = (string)es["component"]; var controlId = (string)es["control"];
        object comp;
        if (!comps.TryGetValue(name, out comp)) throw new Exception("UCI control: no component " + name);
        var d = Descriptor(comp, controlId);
        if (d == null) throw new Exception("UCI control: " + name + " has no control " + controlId);
        var cs = Q.Helper.GetMethod("CreateControlStyle", Q.All).Invoke(null, new[] { comp, d, false });
        Place(cs, es);
        if (es["style"] != null) Q.SetEnum(cs, "VisualStyle", (string)es["style"]);
        if (es["label"] != null) Q.Set(cs, "Label", (string)es["label"]);
        if (es["color"] != null) Q.Set(cs, "Color", Q.C((string)es["color"]));
        if (es["text_color"] != null) { Q.Set(cs, "AutoColorText", false); Q.Set(cs, "TextColor", Q.C((string)es["text_color"])); }
        if (es["font_size"] != null) Q.Set(cs, "FontSize", (double)es["font_size"]);
        if (es["corner_radius"] != null) Q.Set(cs, "CornerRadius", (double)es["corner_radius"]);
        if (es["off_color"] != null) { Q.Set(cs, "IsOffColorOverridden", true); Q.Set(cs, "OffColor", Q.C((string)es["off_color"])); }
        if (es["show_textbox"] != null) Q.Set(cs, "IsTextboxVisible", (bool)es["show_textbox"]);
        Q.Call(layer, "AddChild", cs);
        return cs;
    }

    static object UciText(object layer, JObject es)
    {
        var tb = Activator.CreateInstance(Q.T("QSC.QSys.Design.Graphics.TextBlock"), true);
        Q.Set(tb, "Label", (string)es["text"] ?? "");
        Place(tb, es);
        Q.Set(tb, "TextColor", Q.C((string)es["color"] ?? "#FFFFFFFF"));
        Q.Set(tb, "FontSize", (double?)es["font_size"] ?? 12);
        Q.SetEnum(tb, "HorizontalTextAlignment", (string)es["align"] ?? "Left");
        Q.SetEnum(tb, "VerticalTextAlignment", "Center");
        Q.Call(layer, "AddChild", tb);
        return tb;
    }

    static void Place(object el, JObject es)
    {
        Q.Set(el, "Position", new System.Windows.Point((double?)es["x"] ?? 0, (double?)es["y"] ?? 0));
        Q.Set(el, "Size", new System.Windows.Size((double?)es["w"] ?? 100, (double?)es["h"] ?? 40));
    }

    // ---- read -----------------------------------------------------------------------------
    static JObject Read(string path)
    {
        path = Path.GetFullPath(path);
        var doc = Q.Load(path);
        var core = Q.Get(doc, "Core");
        var res = new JObject { { "path", path }, { "bytes", new FileInfo(path).Length }, { "designer_version", DesignerVersion() },
            { "core", new JObject { { "model", Convert.ToString(Q.Get(core, "CoreModelPretty")) }, { "name", Convert.ToString(Q.Get(core, "Name")) } } } };
        var usb = new JArray();
        foreach (var slot in Q.L(Q.TryGet(Q.TryGet(core, "UsbBridge") ?? new object(), "USBSlots")))
            usb.Add(new JObject { { "name", Convert.ToString(Q.Get(slot, "Name")) }, { "type", Convert.ToString(Q.Get(slot, "UsbType")) },
                { "inputs", Convert.ToString(Q.Get(slot, "InputCount")) }, { "outputs", Convert.ToString(Q.Get(slot, "OutputCount")) } });
        res["usb_slots"] = usb;
        res["inventory"] = new JArray(Q.L(Q.Get(doc, "Inventory")).Select(i => new JObject { { "type", i.GetType().Name }, { "name", Convert.ToString(Q.TryGet(i, "Name")) } }));

        var wires = new List<object>(); var comps = new List<object>(); var pageOf = new Dictionary<object, string>();
        var pagesOut = new JArray();
        foreach (var page in Q.L(Q.Get(doc, "Pages")))
        {
            var kids = Q.L(Q.Get(page, "AllChildren"));
            var title = Convert.ToString(Q.Get(page, "Title"));
            pagesOut.Add(title);
            foreach (var k in kids)
            {
                if (k.GetType().Name == "Component") { comps.Add(k); pageOf[k] = title; }
                else if (k.GetType().Name == "Wire") wires.Add(k);
            }
        }
        res["pages"] = pagesOut;
        var pinRef = new Dictionary<object, string>();
        foreach (var c in comps)
            foreach (var dir in new[] { "Input", "Output" })
            {
                int i = 0;
                foreach (var p in Q.Pins(c, dir)) pinRef[p] = NameOf(c) + (dir == "Input" ? ".in." : ".out.") + (++i);
            }
        Func<object, string> Ref = p => { string r; return pinRef.TryGetValue(p, out r) ? r : "?." + Q.PinName(p); };
        var compsOut = new JArray();
        foreach (var c in comps)
        {
            var o = new JObject { { "name", NameOf(c) }, { "class", (string)Q.Get(c, "ClassName") }, { "label", Convert.ToString(Q.Get(c, "Label")) },
                { "page", pageOf[c] }, { "script_access", Q.Get(c, "ScriptAccess").ToString() } };
            var pos = (System.Windows.Point)Q.Get(c, "Position");
            o["x"] = pos.X; o["y"] = pos.Y;
            var userLabel = Convert.ToString(Q.TryGet(c, "UserLabel"));
            if (!string.IsNullOrEmpty(userLabel)) o["user_label"] = userLabel;
            var csize = Q.TryGet(c, "Size");
            if (csize is System.Windows.Size) { o["w"] = ((System.Windows.Size)csize).Width; o["h"] = ((System.Windows.Size)csize).Height; }
            o["properties"] = Props(c);
            var vals = new JObject();
            var cached = (IDictionary)Q.Get(c, "CachedControlValues");
            foreach (var k in cached.Keys)
            {
                var v = cached[k]; var s = (string)v.GetType().GetField("String").GetValue(v);
                var vo = new JObject();
                if (s != null) vo["string"] = s;
                // A stored value keeps its number and position beside its display string; report both, so a design
                // can be rebuilt from numbers rather than from Designer parsing each string again.
                var rawValue = Convert.ToDouble(v.GetType().GetField("Value").GetValue(v));
                var rawPos = Convert.ToDouble(v.GetType().GetField("Position").GetValue(v));
                if (s != null)
                {
                    if (!double.IsNaN(rawValue)) vo["value"] = rawValue;
                    if (!double.IsNaN(rawPos)) vo["position"] = rawPos;
                }
                else
                {
                    vo["value"] = rawValue;
                    var p = rawPos;
                    vo["position"] = double.IsNaN(p) ? null : (JToken)p;
                    var d = Descriptor(c, Convert.ToString(k));
                    var known = KnownRange((string)Q.Get(c, "ClassName"), Convert.ToString(k));
                    if (known != null) { vo["min"] = known[0]; vo["max"] = known[1]; }
                    else if (d != null && Q.TryF(d, "_MinValue") != null)
                    { vo["min"] = Convert.ToDouble(Q.TryF(d, "_MinValue")); vo["max"] = Convert.ToDouble(Q.TryF(d, "_MaxValue")); }
                }
                vals[Convert.ToString(k)] = vo;
            }
            o["values"] = vals;
            o["pins"] = PinInfo(c);
            compsOut.Add(o);
        }
        res["components"] = compsOut;
        res["wires"] = new JArray(wires.Select(w => new JArray(Ref(Q.Get(w, "PinA")), Ref(Q.Get(w, "PinB")))));
        // Signal Names: every output pin connects to every input pin with the same label (not case-sensitive)
        var signals = new JArray();
        var labelled = pinRef.Keys.Select(p => new { p, sig = Convert.ToString(Q.TryGet(p, "Label")) })
            .Where(x => !string.IsNullOrEmpty(x.sig)).GroupBy(x => x.sig.ToLowerInvariant());
        foreach (var g in labelled)
            foreach (var o in g.Where(x => pinRef[x.p].Contains(".out.")))
                foreach (var i in g.Where(x => pinRef[x.p].Contains(".in.")))
                    signals.Add(new JArray(pinRef[o.p], pinRef[i.p], o.sig));
        res["signals"] = signals;
        // schematic graphics (text blocks, group boxes) for rendering
        var graphics = new JArray();
        foreach (var page in Q.L(Q.Get(doc, "Pages")))
            foreach (var k in Q.L(Q.Get(page, "AllChildren")).Where(k => k.GetType().Namespace == "QSC.QSys.Design.Graphics"))
            {
                var gpos = (System.Windows.Point)Q.Get(k, "Position");
                var go = new JObject { { "type", k.GetType().Name }, { "page", Convert.ToString(Q.Get(page, "Title")) }, { "x", gpos.X }, { "y", gpos.Y } };
                var gsize = Q.TryGet(k, "Size");
                if (gsize is System.Windows.Size) { go["w"] = ((System.Windows.Size)gsize).Width; go["h"] = ((System.Windows.Size)gsize).Height; }
                var text = Convert.ToString(Q.TryGet(k, "Label") ?? Q.TryGet(k, "Text"));
                if (!string.IsNullOrEmpty(text)) go["text"] = text;
                // colours as #AARRGGBB (the form the spec takes) and the font size, where the element has them
                foreach (var cp in new[] { new[] { "TextColor", "color" }, new[] { "Fill", "fill" }, new[] { "StrokeColor", "stroke_color" } })
                {
                    var cv = Q.TryGet(k, cp[0]);
                    if (cv == null) continue;
                    var col = cv.GetType().GetProperty("Color");   // a SolidColorBrush holds its colour
                    var cs2 = Convert.ToString(col != null ? col.GetValue(cv, null) : cv);
                    if (!string.IsNullOrEmpty(cs2) && cs2.StartsWith("#")) go[cp[1]] = cs2;
                }
                var fs = Q.TryGet(k, "FontSize");
                if (fs is double) go["font_size"] = (double)fs;
                graphics.Add(go);
            }
        res["graphics"] = graphics;
        res["snapshots"] = SnapshotBanks(doc);
        var byId = comps.ToDictionary(c => Convert.ToString(Q.Get(c, "Id")), c => c);
        var ucis = new JArray();
        foreach (var panel in Q.L(Q.Get(doc, "WebPanels")))
        {
            var pagesJ = new JArray();
            foreach (var pg in Q.L(Q.Get(panel, "Pages")))
            {
                var els = new JArray();
                foreach (var el in Q.L(Q.Get(pg, "AllChildren")))
                {
                    var pos = (System.Windows.Point)Q.Get(el, "Position");
                    var size = Q.TryGet(el, "Size");
                    var eo = new JObject { { "type", el.GetType().Name }, { "x", pos.X }, { "y", pos.Y } };
                    if (size is System.Windows.Size) { eo["w"] = ((System.Windows.Size)size).Width; eo["h"] = ((System.Windows.Size)size).Height; }
                    var label = Convert.ToString(Q.TryGet(el, "Label"));
                    if (!string.IsNullOrEmpty(label)) eo["label"] = label;
                    if (el.GetType().Name == "ControlStyle")
                    {
                        object comp;
                        eo["component"] = byId.TryGetValue(Convert.ToString(Q.Get(el, "Id")), out comp) ? NameOf(comp) : null;
                        eo["control"] = Convert.ToString(Q.Get(el, "Name"));
                        eo["style"] = Convert.ToString(Q.TryGet(el, "VisualStyle"));
                    }
                    els.Add(eo);
                }
                pagesJ.Add(new JObject { { "name", Convert.ToString(Q.Get(pg, "Title")) }, { "elements", els } });
            }
            ucis.Add(new JObject { { "name", Convert.ToString(Q.Get(panel, "Title")) }, { "pages", pagesJ } });
        }
        res["ucis"] = ucis;
        return res;
    }

    // ---- edit saved files -----------------------------------------------------------------
    // set_values: {path, out_path?, values:[{component, control, value, position}]} - patches stored values
    static JObject SetValues(JObject req)
    {
        var path = Path.GetFullPath((string)req["path"]);
        var outPath = Path.GetFullPath((string)req["out_path"] ?? path);
        var doc = Q.Load(path);
        var comps = AllComponents(doc).ToDictionary(NameOf, c => c);
        var done = new JArray();
        foreach (JObject v in (JArray)req["values"])
        {
            object c;
            if (!comps.TryGetValue((string)v["component"], out c)) throw new Exception("no component " + v["component"]);
            done.Add(StoreValue(c, (string)v["control"], v, new JArray()));
        }
        Save(doc, outPath);
        return new JObject { { "path", outPath }, { "values", done } };
    }

    // edit: {path, out_path, overwrite?, remove:[component names], unwire:[[from, to]], labels:[[endpoint, signal name or ""]],
    //        set:[{component, properties, code}], add:[{name, class | plugin_file, page, x, y, properties, script_access, label}],
    //        graphics:[{page, match?, text?, ...}], wire:[[from, to]]}
    // Removes blocks (and every wire on their pins), removes wires, sets or clears pins' Signal Names, changes existing
    // blocks and schematic text, places new blocks (plugins from their .lua) and wires pins on one page, then saves. Everything else is kept as saved.
    // A block added to a loaded design is written by the save only once attached, so every element is attached first.
    static JObject Edit(JObject req)
    {
        var path = Path.GetFullPath((string)req["path"]);
        var outPath = Path.GetFullPath((string)req["out_path"]);
        if (outPath.Equals(path, StringComparison.OrdinalIgnoreCase)) throw new Exception("out_path must differ from path");
        if (File.Exists(outPath) && (bool?)req["overwrite"] != true) throw new Exception(outPath + " exists");
        var doc = Q.Load(path);
        var comps = AllComponents(doc).ToDictionary(NameOf, c => c);
        var removed = new JArray(); var how = new HashSet<string>();
        foreach (var n in (req["remove"] as JArray ?? new JArray()).Select(t => (string)t))
        {
            object c;
            if (!comps.TryGetValue(n, out c)) throw new Exception("no component " + n);
            var pins = new HashSet<object>(Q.Pins(c, "Input").Concat(Q.Pins(c, "Output")));
            int wiresGone = 0;
            foreach (var page in Q.L(Q.Get(doc, "Pages")))
                foreach (var k in Q.L(Q.Get(page, "AllChildren")).Where(k => k.GetType().Name == "Wire").ToList())
                    if (pins.Contains(Q.Get(k, "PinA")) || pins.Contains(Q.Get(k, "PinB"))) { how.Add(Detach(doc, k)); wiresGone++; }
            how.Add(Detach(doc, c));
            comps.Remove(n);
            removed.Add(new JObject { { "component", n }, { "wires_removed", wiresGone } });
        }
        // unwire: [[from, to]] removes the wire between two pins
        var unwired = new JArray();
        foreach (JArray w in (req["unwire"] as JArray ?? new JArray()))
        {
            var a = ResolvePin(comps, (string)w[0], "Output"); var b = ResolvePin(comps, (string)w[1], "Input");
            var hit = Q.L(Q.Get(doc, "Pages")).SelectMany(pg => Q.L(Q.Get(pg, "AllChildren"))).Where(k => k.GetType().Name == "Wire" &&
                ((Q.Get(k, "PinA") == a && Q.Get(k, "PinB") == b) || (Q.Get(k, "PinA") == b && Q.Get(k, "PinB") == a))).ToList();
            if (hit.Count == 0) throw new Exception("no wire " + w[0] + " -> " + w[1]);
            foreach (var k in hit) how.Add(Detach(doc, k));
            unwired.Add(new JArray(w[0], w[1]));
        }
        var labelled = new JArray();
        foreach (JArray l in (req["labels"] as JArray ?? new JArray()))
        {
            var ep = (string)l[0]; var sig = (string)l[1] ?? "";
            var dir = ep.IndexOf(".in.", StringComparison.OrdinalIgnoreCase) >= 0 ? "Input" : "Output";
            var pin = ResolvePin(comps, ep, dir);
            var before = Convert.ToString(Q.TryGet(pin, "Label"));
            Q.Set(pin, "Label", sig);
            labelled.Add(new JObject { { "pin", ep }, { "was", before }, { "now", sig } });
        }
        // set: [{component, properties:{name: value}, code: "lua"}] changes existing blocks' properties (a Text Controller's
        // control specs are its "config" property, as JSON) and a script block's code
        var set = new JArray();
        foreach (JObject s in (req["set"] as JArray ?? new JArray()))
        {
            object c;
            if (!comps.TryGetValue((string)s["component"], out c)) throw new Exception("no component " + s["component"]);
            var changedProps = new JArray();
            var props = s["properties"] as JObject;
            if (props != null)
            {
                foreach (var kv in props) { Step("set " + kv.Key, () => Q.SetProp(c, kv.Key, Scalar(kv.Value))); changedProps.Add(kv.Key); }
                Step("refresh", () => Q.Refresh(c));
            }
            if (s["code"] != null) Step("code", () => StoreString(c, "code", (string)s["code"]));
            set.Add(new JObject { { "component", (string)s["component"] }, { "properties", changedProps }, { "code", s["code"] != null } });
        }
        // graphics: [{page, match, text?, x?, y?, w?, h?, color?, fill?, stroke_color?, font_size?, remove?}] changes or removes
        // the one text block or group box on that page whose text is exactly match; without match, adds one ({type: text |
        // group_box, page, text, x, y, w, h, ...}, as build's graphics)
        var graphicsDone = new JArray();
        foreach (JObject g in (req["graphics"] as JArray ?? new JArray()))
        {
            var pageName = (string)g["page"];
            var page = Q.L(Q.Get(doc, "Pages")).FirstOrDefault(p => Convert.ToString(Q.Get(p, "Title")) == pageName);
            if (page == null) throw new Exception("graphics: no page " + pageName);
            if (g["match"] == null)
            {
                AddGraphic(Q.L(Q.Get(page, "Layers"))[0], g, graphicsDone.Count);
                graphicsDone.Add(new JObject { { "page", pageName }, { "added", (string)g["text"] ?? "" } });
                continue;
            }
            var match = (string)g["match"];
            var hits = Q.L(Q.Get(page, "AllChildren")).Where(k => k.GetType().Namespace == "QSC.QSys.Design.Graphics"
                && Convert.ToString(Q.TryGet(k, "Label") ?? Q.TryGet(k, "Text")) == match).ToList();
            if (hits.Count != 1) throw new Exception("graphics: " + hits.Count + " graphics on " + pageName + " have the text '" + match + "' (need exactly one)");
            var el = hits[0];
            if ((bool?)g["remove"] == true)
            {
                Detach(doc, el);
                graphicsDone.Add(new JObject { { "page", pageName }, { "removed", match } });
                continue;
            }
            if (g["text"] != null) Q.Set(el, "Label", (string)g["text"]);
            if (g["x"] != null || g["y"] != null)
            {
                var pos = (System.Windows.Point)Q.Get(el, "Position");
                Q.Set(el, "Position", new System.Windows.Point((double?)g["x"] ?? pos.X, (double?)g["y"] ?? pos.Y));
            }
            if (g["w"] != null || g["h"] != null)
            {
                var size = (System.Windows.Size)Q.Get(el, "Size");
                Q.Set(el, "Size", new System.Windows.Size((double?)g["w"] ?? size.Width, (double?)g["h"] ?? size.Height));
            }
            StyleGraphic(el, g);
            graphicsDone.Add(new JObject { { "page", pageName }, { "changed", match } });
        }
        // add: [{name, class | plugin_file, page, x, y, properties, script_access, label}] places new blocks; plugin_file
        // registers a plugin's .lua with Designer's catalog first and places it with its source embedded, as Designer does.
        // New blocks are written by the save only once attached (AttachAll below).
        var added = new JArray();
        foreach (JObject cs in (req["add"] as JArray ?? new JArray()))
        {
            var name = (string)cs["name"];
            if (comps.ContainsKey(name)) throw new Exception("component " + name + " exists");
            var cls = (string)cs["class"];
            JObject pluginInfo = null;
            if (cs["plugin_file"] != null) { pluginInfo = RegisterPlugin(File.ReadAllText((string)cs["plugin_file"])); cls = (string)pluginInfo["class"]; }
            var c = Q.NewComponent(cls);
            // A plugin block is saved with the class Plugin.Add registered (no fingerprint). Designer appends the
            // fingerprint itself when it opens the design (PluginManager.AddPluginComponent, from the embedded source);
            // setting FPClassName here looks up a class the headless catalog doesn't have and fails on a UI dialog.
            var props = cs["properties"] as JObject;
            if (props != null) foreach (var kv in props) Q.SetProp(c, kv.Key, Scalar(kv.Value));
            Q.Refresh(c);
            var pageName = (string)cs["page"];
            var page = Q.L(Q.Get(doc, "Pages")).FirstOrDefault(p => pageName == null || Convert.ToString(Q.Get(p, "Title")) == pageName);
            if (page == null) throw new Exception("no page " + pageName);
            Q.Set(c, "Position", new System.Windows.Point((double?)cs["x"] ?? 0, (double?)cs["y"] ?? 0));
            Q.Call(Q.L(Q.Get(page, "Layers"))[0], "AddChild", c);
            Q.Set(c, "CodeName", name);
            Q.Set(c, "UserLabel", (string)cs["label"] ?? name);
            SetAccess(c, (string)cs["script_access"] ?? "None");
            comps[name] = c;
            var row = new JObject { { "component", name }, { "class", Convert.ToString(Q.Get(c, "ClassName")) }, { "code_name", Convert.ToString(Q.Get(c, "CodeName")) } };
            if (pluginInfo != null) row["plugin"] = pluginInfo;
            added.Add(row);
        }
        // wire: [[from, to]] adds a wire from an output pin to an input pin on the same page (new or existing blocks)
        var wired = new JArray();
        var allWires = Q.L(Q.Get(doc, "Pages")).SelectMany(pg => Q.L(Q.Get(pg, "AllChildren"))).Where(k => k.GetType().Name == "Wire").ToList();
        foreach (JArray w in (req["wire"] as JArray ?? new JArray()))
        {
            string from = (string)w[0], to = (string)w[1];
            var a = ResolvePin(comps, from, "Output");
            var b = ResolvePin(comps, to, "Input");
            if (Q.F(a, "Domain").ToString() != Q.F(b, "Domain").ToString())
                throw new Exception("wire " + from + " -> " + to + ": pin types differ (" + Q.F(a, "Domain") + " vs " + Q.F(b, "Domain") + ")");
            if (allWires.Any(k => Q.Get(k, "PinA") == b || Q.Get(k, "PinB") == b))
                throw new Exception("wire " + from + " -> " + to + ": " + to + " already has a wire (unwire it first)");
            object pa = PageOf(doc, Q.F(a, "Provider")), pb = PageOf(doc, Q.F(b, "Provider"));
            if (pa != pb) throw new Exception("wire " + from + " -> " + to + " crosses pages; use a Signal Name (labels) instead");
            var wire = Activator.CreateInstance(Q.T("QSC.QSys.Design.Wire"), true);
            Q.Set(wire, "PinA", a);
            Q.Set(wire, "PinB", b);
            Q.Call(Q.L(Q.Get(pa, "Layers"))[0], "AddChild", wire);
            allWires.Add(wire);
            wired.Add(new JArray(from, to));
        }
        Step("attach", () => AttachAll(doc));
        Step("save", () => Save(doc, outPath));
        return new JObject { { "path", outPath }, { "removed", removed }, { "unwired", unwired }, { "labels", labelled }, { "set", set }, { "graphics", graphicsDone }, { "added", added }, { "wired", wired }, { "removed_with", new JArray(how) } };
    }

    static void Step(string what, Action a)
    {
        try { a(); }
        catch (Exception e) { var x = e; while (x is System.Reflection.TargetInvocationException && x.InnerException != null) x = x.InnerException; throw new Exception(what + ": " + x.GetType().Name + ": " + x.Message + " @ " + string.Join(" | ", (x.StackTrace ?? "").Split('\n').Where(l => l.Contains("QSC") || l.Contains("QsysHelper")).Take(8).Select(l => l.Trim())), x); }
    }

    // Registers a plugin's Lua source with Designer's catalog, as its plugin manager does for a file in the plugins
    // folder (Plugin.Add, then Catalog.Init), and returns the class a placed block takes: "%PLUGIN%_<Id>", which
    // Designer extends with the source's fingerprint when it opens the design. (C# 5: 9.x compiles this file.)
    static JObject RegisterPlugin(string script)
    {
        var types = LoadedTypes();
        var pt = types.FirstOrDefault(t => t.Name == "Plugin" && t.GetMethod("GetInfoFingerprint", Q.All) != null);
        if (pt == null) throw new Exception("Designer's Plugin type (with GetInfoFingerprint) is not loaded");
        var info = pt.GetMethods(Q.All).First(m => m.Name == "GetInfoFingerprint" && m.GetParameters().Length == 1).Invoke(null, new object[] { script });
        var id = Convert.ToString(Q.Get(info, "Id"));
        var fp = Convert.ToString(Q.Get(info, "Fingerprint"));
        var addM = pt.GetMethods(Q.All).First(m => m.Name == "Add" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string));
        var added = addM.Invoke(null, new object[] { script }) as string;
        var catalog = types.FirstOrDefault(t => t.Name == "Catalog" && t.GetMethod("Init", Q.All, null, Type.EmptyTypes, null) != null);
        if (catalog == null) throw new Exception("Designer's Catalog type (with Init) is not loaded");
        catalog.GetMethod("Init", Q.All, null, Type.EmptyTypes, null).Invoke(null, null);
        var prefixField = pt.GetField("PLUGIN_CLASS_NAME_PREFIX", Q.All);
        var prefix = prefixField != null ? Convert.ToString(prefixField.GetValue(null)) : "%PLUGIN%_";
        var cls = added != null && added.StartsWith(prefix) ? added : prefix + id;
        return new JObject { { "id", id }, { "fingerprint", fp }, { "class", cls } };
    }

    // A schematic text block or group box on a page's layer (build's graphics, edit's graphics.add). A group box
    // goes behind the blocks: n orders several of them.
    static object AddGraphic(object layer, JObject gs, int n)
    {
        var kind = ((string)gs["type"] ?? "text").ToLowerInvariant();
        if (kind == "text") return UciText(layer, gs);
        if (kind != "group_box") throw new Exception("graphic type '" + kind + "' (use text or group_box)");
        var gb = Activator.CreateInstance(Q.T("QSC.QSys.Design.Graphics.GroupBox"), true);
        Q.Set(gb, "Label", (string)gs["text"] ?? "");
        Place(gb, gs);
        StyleGraphic(gb, gs);
        Q.Call(layer, "AddChild", gb);
        var z = gb.GetType().GetProperty("ZOrder", Q.All);   // and below anything added later
        if (z != null && z.CanWrite) z.SetValue(gb, Convert.ChangeType(-1000 - n, z.PropertyType), null);
        return gb;
    }

    static void StyleGraphic(object g, JObject gs)
    {
        if (gs["color"] != null) Q.Set(g, "TextColor", Q.C((string)gs["color"]));
        if (gs["fill"] != null) Q.Set(g, "Fill", Q.C((string)gs["fill"]));
        if (gs["stroke_color"] != null) Q.Set(g, "StrokeColor", Q.C((string)gs["stroke_color"]));
        if (gs["font_size"] != null) Q.Set(g, "FontSize", (double)gs["font_size"]);
    }

    // Snapshot banks: what each captures and which snapshots hold saved data. The saved values are files inside
    // the design ("controlset.<bank>.snapshot.<n>", "controlset.global.snapshot.<n>") in a compressed format the
    // engine writes; they're listed by size and checksum (their last 32 characters), not decoded.
    static JArray SnapshotBanks(object doc)
    {
        var files = new Dictionary<string, byte[]>();
        var cf = Q.TryGet(doc, "CoreFiles");
        if (cf != null)
            foreach (var f in Q.L(cf))
            {
                var fn = Convert.ToString(Q.TryF(f, "FileName"));
                var data = Q.TryF(f, "Contents") as byte[];
                if (fn.StartsWith("controlset.") && data != null) files[fn] = data;
            }
        var banks = new JArray();
        foreach (var b in Q.L(Q.Get(doc, "Snapshots")))
        {
            bool global = b.GetType().Name == "GlobalBank";
            var bj = new JObject { { "name", Convert.ToString(Q.Get(b, "Name")) }, { "global", global },
                { "count", Convert.ToInt32(Q.Get(b, "Count")) }, { "mode", Convert.ToString(Q.Get(b, "Mode")) } };
            var al = FieldUp(b, "_EnableAutoLoad"); var asv = FieldUp(b, "_EnableAutoSave"); var ast = FieldUp(b, "_AutoSaveTimeout");
            if (al != null) bj["autoload"] = (bool)al;
            if (asv != null) bj["autosave"] = (bool)asv;
            if (ast != null) bj["autosave_seconds"] = Convert.ToInt32(ast);
            var comps = new JArray();
            foreach (var sc in Q.L(Q.Get(b, "Components")))
            {
                var dc = Q.TryGet(sc, "DesignComponent");
                var cj = new JObject { { "component", dc == null ? null : NameOf(dc) }, { "all_controls", Convert.ToBoolean(Q.TryGet(sc, "IsInclusive") ?? false) } };
                var ctls = new JArray();
                foreach (var ctl in Q.L(Q.Get(sc, "Controls"))) ctls.Add(Convert.ToString(Q.Get(ctl, "CodeName")));
                cj["controls"] = ctls;
                comps.Add(cj);
            }
            bj["components"] = comps;
            string fileKey = global ? "global" : null;
            var placed = new JArray();
            foreach (var pc in Q.L(Q.Get(b, "PlacedComponents")))
            {
                string page = null;
                foreach (var pg in Q.L(Q.Get(doc, "Pages")))
                    if (Q.L(Q.Get(pg, "AllChildren")).Contains(pc)) page = Convert.ToString(Q.Get(pg, "Title"));
                placed.Add(new JObject { { "name", NameOf(pc) }, { "page", page } });
                if (fileKey == null) fileKey = Convert.ToString(Q.GetProp(pc, "code_name"));
            }
            bj["placed"] = placed;
            var saved = new JArray();
            if (fileKey != null)
                foreach (var kv in files.Where(kv => kv.Key.StartsWith("controlset." + fileKey + ".snapshot.")).OrderBy(kv => kv.Key.Length).ThenBy(kv => kv.Key))
                {
                    int n; int.TryParse(kv.Key.Substring(kv.Key.LastIndexOf('.') + 1), out n);
                    var data = kv.Value;
                    var tail = data.Length >= 32 ? Encoding.ASCII.GetString(data, data.Length - 32, 32) : "";
                    saved.Add(new JObject { { "snapshot", n }, { "bytes", data.Length }, { "checksum", tail } });
                }
            bj["saved"] = saved;
            banks.Add(bj);
        }
        return banks;
    }

    // A field by name on the object's class or any base class (private fields of a base aren't found otherwise).
    static object FieldUp(object o, string name)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(o);
        }
        return null;
    }

    // The schematic page a block sits on.
    static object PageOf(object doc, object comp)
    {
        foreach (var page in Q.L(Q.Get(doc, "Pages")))
            if (Q.L(Q.Get(page, "AllChildren")).Contains(comp)) return page;
        throw new Exception("block " + NameOf(comp) + " is on no schematic page");
    }

    // Every type in the loaded assemblies (a mixed-mode one may load only partly).
    static List<Type> LoadedTypes()
    {
        var list = new List<Type>();
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            try { list.AddRange(a.GetTypes()); }
            catch (System.Reflection.ReflectionTypeLoadException e) { list.AddRange(e.Types.Where(t => t != null)); }
            catch { }
        }
        return list;
    }

    // Takes a schematic object off its page: finds the layer that holds it (wires and blocks are added with
    // AddChild on a page's layer) and removes it there. Returns how.
    static string Detach(object doc, object o)
    {
        var seen = new List<string>();
        foreach (var page in Q.L(Q.Get(doc, "Pages")))
            foreach (var layer in Q.L(Q.Get(page, "Layers")))
            {
                var kids = Q.TryGet(layer, "Children") ?? Q.TryGet(layer, "AllChildren");
                if (kids == null || !Q.L(kids).Contains(o)) continue;
                foreach (var m in new[] { "RemoveChild", "Remove" })
                {
                    var mi = layer.GetType().GetMethods(Q.All).FirstOrDefault(x => x.Name == m && x.GetParameters().Length == 1);
                    if (mi != null) { mi.Invoke(layer, new[] { o }); return layer.GetType().Name + "." + m; }
                }
                var rm = kids.GetType().GetMethods(Q.All).FirstOrDefault(x => x.Name == "Remove" && x.GetParameters().Length == 1);
                if (rm != null) { rm.Invoke(kids, new[] { o }); return layer.GetType().Name + ".Children.Remove"; }
                seen.AddRange(layer.GetType().GetMethods(Q.All).Select(x => x.Name).Where(x => x.Contains("Remove") || x.Contains("Child")).Distinct());
            }
        throw new Exception("cannot remove a " + o.GetType().Name + (seen.Count == 0 ? ": no layer holds it" : "; the layer's methods: " + string.Join(", ", seen)));
    }

    // copy: {path, out_path, script_access?} - a copy, optionally with every block's Script Access changed
    static JObject Copy(JObject req)
    {
        var path = Path.GetFullPath((string)req["path"]);
        var outPath = Path.GetFullPath((string)req["out_path"]);
        if (File.Exists(outPath) && (bool?)req["overwrite"] != true) throw new Exception(outPath + " exists");
        var doc = Q.Load(path);
        int changed = 0;
        if (req["script_access"] != null)
            foreach (var c in AllComponents(doc)) { SetAccess(c, (string)req["script_access"]); changed++; }
        Save(doc, outPath);
        return new JObject { { "path", outPath }, { "script_access_changed", changed } };
    }
}
