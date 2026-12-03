using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

internal static class PlanEvidence {
    internal static void Save(Assembly assembly, string output) {
        using var file=File.CreateText(Path.Combine(output,"method-plans.jsonl"));
        var flags=BindingFlags.DeclaredOnly|BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
        foreach(var type in assembly.GetTypes()) {
            foreach(var method in type.GetMethods(flags)) {
                foreach(var attribute in method.GetCustomAttributesData()) {
                    if(attribute.AttributeType.FullName!="Seamless.FLinq.ExecutionPlanAttribute") continue;
                    var args=attribute.ConstructorArguments;
                    if(args.Count<2||args[1].Value is not string raw)
                        throw new InvalidDataException($"Unknown plan attribute on {type.FullName}.{method.Name}");
                    using var plan=JsonDocument.Parse(raw);
                    file.WriteLine(JsonSerializer.Serialize(new {
                        type=type.FullName,method=method.Name,method.MetadataToken,
                        version=args[0].Value,plan=plan.RootElement
                    }));
                }
            }
        }
    }
}
