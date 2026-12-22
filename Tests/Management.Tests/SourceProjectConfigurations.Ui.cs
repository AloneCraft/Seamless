using System.Collections;
using System.Reflection;
using Seamless.Management;

namespace Management.Tests;

public sealed partial class SourceProjectConfigurations{
    private static object? Get(object target,string field)=>target.GetType().GetField(field,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.GetValue(target);
    private static SourceSnapshot Current(object document)=>(SourceSnapshot)Get(document,"現在")!;
}
