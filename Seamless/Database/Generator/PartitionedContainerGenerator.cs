using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Seamless.Database.Generator;

/// <summary>
/// 独自の保存先の表だけを持つコンテナーを作る。<c>[PartitionedContainer]</c> を付けた partial クラスの、入れ子の <c>ITables</c> にあるプロパティが表になる。
/// 錠の型引数は生成したコードの中だけに現れ、合わない組み合わせはここでエラーにする。
/// 設計：Document/refactoring-designs/20261226-独自の保存先の同時利用の決まり.md。
/// </summary>
[Generator]
public sealed class PartitionedContainerGenerator:IIncrementalGenerator{
    private const string Collections="Seamless.Collections.Partitioned.";
    private const string Prefix="global::"+Collections;
    private const int MaxTables=64;
    // 定数の値は、Seamless.Collections.Partitioned の ContainerLockKind と TableLockKind に合わせる
    private const int PerTable=0;
    private const int Database=1;
    private const int SingleUser=2;
    private const int TableLock=0;
    private const int RangeLock=1;
    private static readonly DiagnosticDescriptor InvalidContainer=new("SDB019","独自の保存先のコンテナーの宣言を確認してください",
        "コンテナー '{0}' を作れません。{1}","Seamless.Database.Generator",DiagnosticSeverity.Error,true);
    private static readonly DiagnosticDescriptor InvalidLock=new("SDB020","錠の組み合わせが合いません",
        "表 '{0}' の錠を選べません。{1}","Seamless.Database.Generator",DiagnosticSeverity.Error,true);
    private sealed record Output(string Name,string? Source,ImmutableArray<Diagnostic> Errors);
    public void Initialize(IncrementalGeneratorInitializationContext context){
        var outputs=context.SyntaxProvider.ForAttributeWithMetadataName(Collections+"PartitionedContainerAttribute",
            static (node,_)=>node is ClassDeclarationSyntax,static (attributed,_)=>Create(attributed));
        context.RegisterSourceOutput(outputs,static (production,output)=>{
            foreach(var error in output.Errors){
                production.ReportDiagnostic(error);
            }
            if(output.Source is not null){
                production.AddSource(output.Name+".Partitioned.g.cs",SourceText.From(output.Source,Encoding.UTF8));
            }else{
            }
        });
    }
    private static Output Create(GeneratorAttributeSyntaxContext attributed){
        var type=(INamedTypeSymbol)attributed.TargetSymbol;
        var errors=ImmutableArray.CreateBuilder<Diagnostic>();
        var name=type.ToDisplayString();
        void Refuse(ISymbol at,string reason)=>errors.Add(Diagnostic.Create(InvalidContainer,at.Locations.FirstOrDefault(),type.Name,reason));
        if(type.ContainingType is not null||type.IsGenericType||type.IsStatic||type.IsAbstract){
            Refuse(type,"入れ子、総称、static、abstract でないクラスにしてください。");
        }else if(!((ClassDeclarationSyntax)attributed.TargetNode).Modifiers.Any(SyntaxKind.PartialKeyword)){
            Refuse(type,"partial を付けてください。");
        }else{
        }
        var kind=Kind(attributed.Attributes[0]);
        string container;
        string table;
        switch(kind){
            case PerTable:
                container="SeparateLocks";
                table="TableLock";
                break;
            case Database:
                container="DatabaseLock";
                table="GuardedByDatabase";
                break;
            case SingleUser:
                container=table="SingleUser";
                break;
            default:
                Refuse(type,"知らない錠の種類です。");
                container=table="";
                break;
        }
        var stores=new StringBuilder();
        var creates=new StringBuilder();
        var names=new StringBuilder();
        var entries=new StringBuilder();
        var count=0;
        var declared=type.GetTypeMembers("ITables").FirstOrDefault(static member=>member.TypeKind==TypeKind.Interface);
        if(declared is null){
            Refuse(type,"表を、入れ子のインターフェイス ITables のプロパティで宣言してください。");
        }else{
            foreach(var member in declared.GetMembers()){
                if(member is IMethodSymbol{AssociatedSymbol:not null}){
                    continue;
                }else{
                }
                if(member is not IPropertySymbol{IsIndexer:false,IsStatic:false,GetMethod:not null,SetMethod:null} property||Shape(property.Type) is not {} shape){
                    Refuse(member,$"ITables の '{member.Name}' は、Seamless.Collections.Partitioned の Set、HashSet、Dictionary のどれかを返す、get だけのプロパティにしてください。");
                    continue;
                }else{
                }
                var each=table;
                if(property.GetAttributes().FirstOrDefault(static attribute=>attribute.AttributeClass?.ToDisplayString()==Collections+"TableLockAttribute") is {} selected){
                    if(kind==Database){
                        errors.Add(Diagnostic.Create(InvalidLock,property.Locations.FirstOrDefault(),property.Name,"DB全体の錠が全部の表を守るので、表ごとの指定を外してください。"));
                    }else if(kind==SingleUser){
                        errors.Add(Diagnostic.Create(InvalidLock,property.Locations.FirstOrDefault(),property.Name,"1人専用のコンテナーでは、表は錠を持ちません。表ごとの指定を外してください。"));
                    }else if(Kind(selected)==TableLock){
                    }else if(Kind(selected)==RangeLock){
                        each="RangeLock";
                    }else{
                        errors.Add(Diagnostic.Create(InvalidLock,property.Locations.FirstOrDefault(),property.Name,"知らない錠の種類です。"));
                    }
                }else{
                }
                var identifier="@"+property.Name;
                var arguments=string.Join(",",((INamedTypeSymbol)property.Type).TypeArguments.Select(static argument=>argument.ToDisplayString(GeneratorHelpers.完全修飾形式)))+","+Prefix+each;
                stores.Append($"    public {Prefix}{shape}Store<{arguments}> {identifier}{{get;}}\n");
                creates.Append($"        this.{identifier}=this.Create{shape}<{arguments}>(\"{property.Name}\");\n");
                names.Append($"        {identifier}=1UL<<{count},\n");
                entries.Append($"        public {Prefix}{shape}<{arguments}> {identifier}=>group.Table<{Prefix}{shape}<{arguments}>>({count});\n");
                count++;
            }
            if(count is 0 or >MaxTables&&errors.Count==0){
                Refuse(declared,$"表は1つから{MaxTables}個までです。");
            }else{
            }
        }
        if(errors.Count!=0){
            return new(name,null,errors.ToImmutable());
        }else{
        }
        var space="";
        if(!type.ContainingNamespace.IsGlobalNamespace){
            space="namespace "+type.ContainingNamespace.ToDisplayString()+";\n";
        }else{
        }
        return new(name,$$"""
            // <auto-generated/>
            #nullable enable
            {{space}}partial class @{{type.Name}}:{{Prefix}}PartitionedContainer<{{Prefix}}{{container}}>{
                /// <param name="expectedCount">1つの表に入る件数の見込み。</param>
                public @{{type.Name}}(global::Seamless.Execution.Store store,long expectedCount=0):base(store,expectedCount){
            {{creates}}    }
            {{stores}}    /// <summary>使い始めるときに選ぶ表。</summary>
                [global::System.Flags]public enum Tables:ulong{
                    None=0,
            {{names}}    }
                /// <summary>選んだ表を、読むために使い始める。錠はここで、決まった順番で1回だけ取る。範囲の錠の表は、行の操作ごとに守る。</summary>
                public Use BeginRead(Tables tables)=>new(this.Begin((ulong)tables,0));
                /// <summary>選んだ表を、変えるために使い始める。読むだけの表は、別に選ぶ。</summary>
                public Use BeginWrite(Tables writes,Tables reads=Tables.None)=>new(this.Begin((ulong)reads,(ulong)writes));
                /// <summary>選んだ表を、全体で押さえて使い始める。範囲の錠の表も、終わるまでほかの人は使えない。ほかの錠では BeginWrite と同じ。</summary>
                public Use BeginExclusive(Tables writes,Tables reads=Tables.None)=>new(this.Begin((ulong)reads,(ulong)writes,true));
                /// <summary>1つの使用区間。破棄すると、選んだ表の錠を全部離す。</summary>
                public readonly struct Use(global::Seamless.Collections.Partitioned.TableGroup group):global::System.IDisposable{
            {{entries}}        public void Dispose()=>group.Dispose();
                }
            }

            """,[]);
    }
    private static int Kind(AttributeData attribute){
        if(attribute.ConstructorArguments is [{Value:int kind},..]){
            return kind;
        }else{
            return -1;
        }
    }
    private static string? Shape(ITypeSymbol type){
        if(type is not INamedTypeSymbol named||named.ContainingNamespace.ToDisplayString()+"."!=Collections){
            return null;
        }else{
            return named.MetadataName switch{
                "Set`2"=>"Set",
                "HashSet`1"=>"HashSet",
                "Dictionary`2"=>"Dictionary",
                _=>null,
            };
        }
    }
}
