using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

// Sa.Addin.FallbackTest <add-in dll> <out-dir> <file>...
static class Program
{
    static MethodInfo _call;

    static Dictionary<string, object> Call(string method, Dictionary<string, object> p)
    {
        try { return (Dictionary<string, object>)_call.Invoke(null, new object[] { method, p }); }
        catch (TargetInvocationException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
    }

    static int Main(string[] args)
    {
        var asm = Assembly.LoadFrom(Path.GetFullPath(args[0]));
        var client = asm.GetType("Cloakwing.OfficeAddIn.EngineClient", true);
        client.GetProperty("ForceLocal").SetValue(null, true);          // no host: fallback only
        _call = client.GetMethod("Call");
        string outDir = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(outDir);
        Console.WriteLine((IntPtr.Size == 4 ? "32-bit" : "64-bit") + " process, add-in loaded from " + Path.GetDirectoryName(asm.Location));

        var ping = Call("host.ping", new Dictionary<string, object>());
        var features = (Dictionary<string, object>)ping["features"];
        Console.WriteLine("features: " + string.Join(" ", features.Select(f => f.Key + "=" + f.Value)));
        bool ok = (bool)features["rules"] && !(bool)features["ml"] && !(bool)features["vault"] && (bool)features["docx"] && (bool)features["xlsx"];

        foreach (string file in args.Skip(2))
        {
            string path = Path.GetFullPath(file);
            var open = Call("review_open", new Dictionary<string, object> { { "path", path } });
            var detections = ((object[])open["detections"]).Cast<Dictionary<string, object>>().ToList();
            var names = (Dictionary<string, object>)open["names"];
            ok &= (bool)names["done"];                                   // no name model: nothing left to check
            var spans = detections.Where(d => (bool)d["mask"])
                .Select(d => (object)new Dictionary<string, object> { { "start", d["start"] }, { "end", d["end"] }, { "type", d["type"] } }).ToArray();
            string output = Path.Combine(outDir, "fallback" + Path.GetExtension(path));
            var applied = Call("review_apply", new Dictionary<string, object> { { "path", path }, { "spans", spans }, { "output_path", output } });
            Console.WriteLine(Path.GetFileName(path) + ": " + detections.Count + " detections, " + applied["masked"] + " masked -> " + Path.GetFileName(output));
            ok &= File.Exists(output) && Convert.ToInt32(applied["masked"]) > 0;

            try
            {
                Call("rehydrate", new Dictionary<string, object> { { "text", "[SSN_1]" }, { "session_id", applied["session_id"] } });
                Console.WriteLine("  ERROR: a one-way copy was restored"); ok = false;
            }
            catch (InvalidOperationException ex) { Console.WriteLine("  restore refused: " + ex.Message); }
        }
        Console.WriteLine("using fallback: " + client.GetProperty("UsingFallback").GetValue(null));
        ok &= (bool)client.GetProperty("UsingFallback").GetValue(null);
        Console.WriteLine(ok ? "FALLBACK PASS" : "FALLBACK FAIL");
        return ok ? 0 : 1;
    }
}
