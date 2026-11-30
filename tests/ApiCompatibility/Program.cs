using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Versioning;

static (string Identity,string Framework,HashSet<string> Surface) Snapshot(string path)
{
    path=Path.GetFullPath(path);
    var context=new AssemblyLoadContext(Guid.NewGuid().ToString(),true);
    context.Resolving+=(ctx,name)=>{
        string dependency=Path.Combine(Path.GetDirectoryName(path)!,name.Name+".dll");
        return File.Exists(dependency)?ctx.LoadFromAssemblyPath(dependency):null;
    };
    var asm=context.LoadFromAssemblyPath(path);
    var surface=new HashSet<string>(StringComparer.Ordinal);
    const BindingFlags flags=BindingFlags.Public|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly;
    foreach(var type in asm.GetExportedTypes())
    {
        string prefix=type.FullName!;
        surface.Add($"type {prefix} {type.Attributes} base={type.BaseType}");
        foreach(var iface in type.GetInterfaces()) surface.Add($"{prefix} interface {iface}");
        foreach(var m in type.GetMembers(flags))
        {
            if(m is Type) continue;
            string extra=m switch {
                MethodBase method=>$" {method.Attributes} "+string.Join(";",method.GetParameters().Select(p=>$"{p.Position}:{p.Name}:{p.Attributes}:{(p.HasDefaultValue?p.RawDefaultValue:"")}")),
                FieldInfo field=>$" {field.Attributes} "+(field.IsLiteral?field.GetRawConstantValue():""),
                PropertyInfo property=>$" {property.Attributes}",
                EventInfo evt=>$" {evt.Attributes}",
                _=>""
            };
            surface.Add($"{prefix} {m.MemberType} {m}{extra}");
        }
    }
    return (asm.FullName!,asm.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName??"",surface);
}
if(args.Length!=2) throw new ArgumentException("baseline.dll candidate.dll required");
var old=Snapshot(args[0]); var current=Snapshot(args[1]);
var missing=old.Surface.Except(current.Surface).Order().ToArray();
var added=current.Surface.Except(old.Surface).Order().ToArray();
Console.WriteLine($"Baseline public surface: {old.Surface.Count}; candidate: {current.Surface.Count}; missing/changed: {missing.Length}; added: {added.Length}");
foreach(string m in missing) Console.WriteLine("MISSING "+m);
foreach(string m in added) Console.WriteLine("ADDED "+m);
if(old.Identity!=current.Identity || old.Framework!=current.Framework || missing.Length!=0)
    throw new Exception("Baseline public reflection surface or assembly identity changed");
Console.WriteLine("Pinned baseline API reflection check passed. Not a full binary consumer or upstream compatibility test.");
