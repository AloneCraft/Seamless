using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
namespace Seamless.Linq.Analyzers;
/// <summary>
/// <c>FieldSet</c> のキーと要素に使えない型を、コンパイルエラーにする。型名を書いた場所と、<c>FieldSet.Create</c> の呼び出しを調べる。
/// 使えるのは、中身だけで書き出すバイトが1通りに決まる型。型引数のままの型と、参照するアセンブリーの見えないフィールドは、ここでは分からないので通す。
/// 実行時に、最初に使ったところで例外になる。
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FieldSetAnalyzer:DiagnosticAnalyzer{
    private const string CollectionsNamespace="Seamless.Collections";
    // 型引数を膨らませながら自分を持つ型（A<T> の中の A<T[]>）は、同じ型が二度と出ないので、調べた型の数で止める。
    private const int MaximumTypes=256;
    // 重なりを調べるときの、構造体の入れ子の深さ。これより深いところは調べず、実行時の検査に任せる。
    private const int MaximumOverlapDepth=8;
    // 参照型の null 許容の ? は、使えるかどうかに関係しないので、文に出さない。
    private static readonly SymbolDisplayFormat TypeFormat=SymbolDisplayFormat.CSharpErrorMessageFormat.RemoveMiscellaneousOptions(
        SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier|SymbolDisplayMiscellaneousOptions.UseAsterisksInMultiDimensionalArrays);
    private static readonly DiagnosticDescriptor UnusableTypeRule=new(
        "SEAMFIELD001",
        "FieldSet に使用できない型があります",
        "FieldSet に使用できない型があります（{0}）。使用できるのは、中身だけでバイトが1通りに決まる型です",
        "Correctness",
        DiagnosticSeverity.Error,
        true,
        customTags:[WellKnownDiagnosticTags.NotConfigurable]);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics=>[UnusableTypeRule];
    public override void Initialize(AnalysisContext context){
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeName,SyntaxKind.GenericName);
        context.RegisterOperationAction(AnalyzeInvocation,OperationKind.Invocation);
    }
    private static void AnalyzeName(SyntaxNodeAnalysisContext context){
        var name=(GenericNameSyntax)context.Node;
        // 文書コメントの cref は、型を使っているわけではない。
        if(name.Identifier.ValueText!="FieldSet"||name.IsPartOfStructuredTrivia()||!UnorderedEnumerableAnalyzer.ShouldAnalyze(context.Options,name.SyntaxTree)){
            return;
        }else{
        }
        if(context.SemanticModel.GetSymbolInfo(name,context.CancellationToken).Symbol is INamedTypeSymbol{IsUnboundGenericType:false,MetadataName:"FieldSet`1" or "FieldSet`2"} type&&IsInCollections(type)
            &&Check(type.TypeArguments,name.GetLocation()) is{} diagnostic){
            context.ReportDiagnostic(diagnostic);
        }else{
        }
    }
    private static void AnalyzeInvocation(OperationAnalysisContext context){
        var invocation=(IInvocationOperation)context.Operation;
        var method=invocation.TargetMethod;
        if(method.Name!="Create"||method.ContainingType is not{MetadataName:"FieldSet"} type||!IsInCollections(type)||!UnorderedEnumerableAnalyzer.ShouldAnalyze(context)){
            return;
        }else{
        }
        if(Check(method.TypeArguments,invocation.Syntax.GetLocation()) is{} diagnostic){
            context.ReportDiagnostic(diagnostic);
        }else{
        }
    }
    /// <summary>型引数は、キーと要素の2つか、キーを兼ねる要素の1つ。同じ場所には1つだけ出し、使えない列を全部並べる。</summary>
    private static Diagnostic? Check(ImmutableArray<ITypeSymbol> arguments,Location location){
        List<UnusableColumn> found;
        if(arguments.Length==1){
            // 実行時は、値を1つ持つ行の型で包んで調べるので、調べる型が1つ多い
            found=new Search("要素",null,1).Run(arguments[0]);
        }else{
            found=new Search("キー",null,0).Run(arguments[0]);
            var keyColumn=FindKeyColumn(arguments[1],arguments[0]);
            var elements=new Search("要素",keyColumn,0).Run(arguments[1]);
            // キーをほかの列から作る行では、どの列がキーか分からない。キーで知らせた型を、列でもう一度知らせない。
            if(keyColumn is null){
                elements.RemoveAll(element=>found.Any(key=>key.Type==element.Type));
            }else{
            }
            found.AddRange(elements);
        }
        if(found.Count>0){
            return Diagnostic.Create(UnusableTypeRule,location,string.Join("、",found.Select(static column=>column.Description)));
        }else{
            return null;
        }
    }
    /// <summary>行が <c>Key</c> をそのまま持つ列。キーを計算で作る行では null。</summary>
    private static IFieldSymbol? FindKeyColumn(ITypeSymbol element,ITypeSymbol key){
        var record=element.AllInterfaces.FirstOrDefault(item=>item.MetadataName=="IRecord`1"&&IsInCollections(item)&&SymbolEqualityComparer.Default.Equals(item.TypeArguments[0],key));
        if(record?.GetMembers("Key").FirstOrDefault() is{} member&&element.FindImplementationForInterfaceMember(member) is{} property){
            return Fields(property.ContainingType).FirstOrDefault(field=>ColumnName(field)==property.Name);
        }else{
            return null;
        }
    }
    /// <summary>
    /// インスタンスのフィールド。標準ライブラリーなどの参照用のアセンブリーは、構造体の private のフィールドの代わりに
    /// <c>_dummy</c> と <c>_dummyPrimitive</c> を置く。本当の型ではないので除く。
    /// </summary>
    private static IEnumerable<IFieldSymbol> Fields(INamedTypeSymbol type)=>type.GetMembers().OfType<IFieldSymbol>()
        .Where(static field=>!field.IsStatic&&(field.Name is not("_dummy" or "_dummyPrimitive")||!field.DeclaringSyntaxReferences.IsEmpty));
    // 自動で作られたフィールドの名前 <Key>k__BackingField から、書いたとおりの名前を取り出す。
    private static string ColumnName(IFieldSymbol field){
        var end=field.Name.LastIndexOf('>');
        if(field.Name.StartsWith("<",System.StringComparison.Ordinal)&&end>0){
            return field.Name.Substring(1,end-1);
        }else{
            return field.Name;
        }
    }
    // 標準の数・文字・string・DateTime と列挙型。中のフィールドを調べなくてよい。
    private static bool IsScalar(ITypeSymbol type)=>type.TypeKind==TypeKind.Enum
        ||type.SpecialType is>=SpecialType.System_Boolean and<=SpecialType.System_UIntPtr or SpecialType.System_DateTime;
    private static bool IsInCollections(INamedTypeSymbol type)=>type.ContainingType is null&&type.ContainingNamespace?.ToDisplayString()==CollectionsNamespace;
    private static bool IsSystemType(ITypeSymbol type,string name)=>type.Name==name&&type.ContainingType is null&&type.ContainingNamespace?.ToDisplayString()=="System";
    private static bool IsInSystem(INamedTypeSymbol type){
        var space=type.ContainingNamespace;
        while(space is{IsGlobalNamespace:false,ContainingNamespace.IsGlobalNamespace:false}){
            space=space.ContainingNamespace;
        }
        return space?.Name=="System";
    }
    // List<T> などは、同じ中身でも、空きの大きさや変更した回数でバイトが変わる。
    private static bool InheritsSystemClass(ITypeSymbol type){
        for(var current=type.BaseType;current is not null;current=current.BaseType){
            if(current.SpecialType!=SpecialType.System_Object&&IsInSystem(current)){
                return true;
            }else{
            }
        }
        return false;
    }
    private static bool IsFloating(ITypeSymbol type)=>type.SpecialType is SpecialType.System_Single or SpecialType.System_Double||IsSystemType(type,"Half");
    // どの幅の Vector も、中は整数のフィールドだけで、小数であることがフィールドからは分からない。
    private static bool IsVector(INamedTypeSymbol type)=>type.TypeArguments.Length==1&&type.ContainingNamespace?.ToDisplayString() switch{
        "System.Runtime.Intrinsics"=>type.Name is "Vector64" or "Vector128" or "Vector256" or "Vector512",
        "System.Numerics"=>type.Name=="Vector",
        _=>false
    };
    /// <summary>
    /// 1つの型の中を、入れ子の先までたどって、使えない列を集める。同じ型は1回だけ調べる。
    /// 調べた型の数は、実行時と同じに数える。中の列を調べる構造体とクラスを数え、整数などの基本の型、列挙型、string、配列は数えない。
    /// <paramref name="wrappers"/> は、実行時がこの型の外側で数える型の数。
    /// </summary>
    private sealed class Search(string owner,IFieldSymbol? keyColumn,int wrappers){
        private readonly HashSet<ITypeSymbol> visited=new(SymbolEqualityComparer.Default);
        private readonly HashSet<ITypeSymbol> open=new(SymbolEqualityComparer.Default);
        private readonly List<UnusableColumn> found=[];
        internal List<UnusableColumn> Run(ITypeSymbol type){
            this.Visit(type,"");
            if(this.Counted>=MaximumTypes){
                this.found.Clear();
                this.Add("",type,"入れ子の型が多すぎるか、終わらない");
            }else{
            }
            return this.found;
        }
        private int Counted=>this.visited.Count+wrappers;
        private void Add(string path,ITypeSymbol type,string reason)=>this.found.Add(new(owner,path,type.ToDisplayString(TypeFormat),reason));
        private void Visit(ITypeSymbol type,string path){
            // 型の間違い（Error）は、コンパイラーが別にエラーにする。
            if(type.TypeKind is TypeKind.TypeParameter or TypeKind.Error){
                return;
            }else if(IsScalar(type)){
                this.CountScalar(type);
            }else if(type is IArrayTypeSymbol{Rank:1} array){
                this.Visit(array.ElementType,path+"[]");
            }else if(type is INamedTypeSymbol named&&Refuse(named) is null){
                this.VisitFields(named,path);
            }else{
                this.Add(path,type,Refuse(type)!);
            }
        }
        /// <summary>decimal と日時は、実行時には中の列を調べる構造体なので、数だけ数える。</summary>
        private void CountScalar(ITypeSymbol type){
            if(type is INamedTypeSymbol named&&(type.SpecialType is SpecialType.System_Decimal or SpecialType.System_DateTime)&&this.Counted<MaximumTypes){
                this.visited.Add(named);
            }else{
            }
        }
        /// <summary>型そのものを見ただけで使えないと分かる理由。中を調べる型では null。</summary>
        private static string? Refuse(ITypeSymbol type){
            switch(type.TypeKind){
                case TypeKind.Array:
                    return "多次元の配列";
                case TypeKind.Pointer:
                case TypeKind.FunctionPointer:
                    return "ポインターは保存できない";
                case TypeKind.Interface:
                    return "インターフェースは中身の型が決まらない";
                case TypeKind.Delegate:
                    return "デリゲートは保存できない";
                case TypeKind.Dynamic:
                    return "中身の型が決まらない";
                case TypeKind.Class when type.SpecialType==SpecialType.System_Object:
                    return "中身の型が決まらない";
                case TypeKind.Class when IsInSystem((INamedTypeSymbol)type):
                    return "System のクラスは string だけ使える";
                case TypeKind.Class when !type.IsSealed:
                    return "sealed でない";
                case TypeKind.Class when InheritsSystemClass(type):
                    return "System のクラスを継いでいる";
                case TypeKind.Struct when type is INamedTypeSymbol structure&&IsVector(structure)&&IsFloating(structure.TypeArguments[0]):
                    return "中の小数の値をそろえられない";
                default:
                    return null;
            }
        }
        private void VisitFields(INamedTypeSymbol type,string path){
            if(this.open.Contains(type)){
                this.Add(path,type,"自分を含む");
                return;
            }else if(this.Counted>=MaximumTypes||!this.visited.Add(type)){
                return;
            }else{
            }
            this.open.Add(type);
            for(var current=type;current is not null;current=current.BaseType){
                var fields=Fields(current).ToArray();
                foreach(var field in fields){
                    if(SymbolEqualityComparer.Default.Equals(field,keyColumn)){
                        // キーで知らせるので、ここでは知らせない。型の数は、実行時と同じく要素の中でも数える
                        var reported=this.found.Count;
                        this.Visit(field.Type,"");
                        this.found.RemoveRange(reported,this.found.Count-reported);
                        continue;
                    }else{
                    }
                    var column=ColumnName(field);
                    if(path.Length>0){
                        column=path+"."+column;
                    }else{
                    }
                    if(FindOverlap(field,fields) is{} other){
                        var reason="値をそろえられない";
                        if(HoldsReference(field)||HoldsReference(other)){
                            reason="同じ場所を違う中身として読むことがある";
                        }else{
                        }
                        this.Add(column,field.Type,"列 "+ColumnName(other)+" と重なっていて、"+reason);
                    }else if(!field.IsFixedSizeBuffer){
                        this.Visit(field.Type,column);
                    }else{
                    }
                }
            }
            this.open.Remove(type);
        }
    }
    /// <summary>
    /// 重なると使えなくなる、ほかの列。値をそろえる必要がある列は、どの列とも重ねられない。参照型を持つ列も、同じ型どうしを含めて重ねられない。
    /// 場所（FieldOffset）はソースの型でしか読めないので、ほかの型は実行時の検査に任せる。
    /// </summary>
    private static IFieldSymbol? FindOverlap(IFieldSymbol field,IFieldSymbol[] fields){
        if(OffsetOf(field) is not{} from){
            return null;
        }else{
        }
        var to=from+MinimumSize(field,0);
        var overlapped=fields.Where(other=>!ReferenceEquals(other,field)&&OffsetOf(other) is{} start&&start<to&&from<start+MinimumSize(other,0));
        if(HoldsReference(field)||NeedsNormalization(field,0)){
            return overlapped.FirstOrDefault();
        }else{
            return null;
        }
    }
    private static bool HoldsReference(IFieldSymbol field)=>!field.IsFixedSizeBuffer&&(field.Type.IsReferenceType||!field.Type.IsUnmanagedType);
    private static int? OffsetOf(IFieldSymbol field){
        foreach(var attribute in field.GetAttributes()){
            if(attribute.AttributeClass?.ToDisplayString()=="System.Runtime.InteropServices.FieldOffsetAttribute"&&attribute.ConstructorArguments.Length==1&&attribute.ConstructorArguments[0].Value is int offset){
                return offset;
            }else{
            }
        }
        return null;
    }
    /// <summary>等しい値でもバイトが違うことがあり、保存する前に1つの形へそろえる型を、中に持つか。</summary>
    private static bool NeedsNormalization(IFieldSymbol field,int depth){
        var type=field.Type;
        if(field.IsFixedSizeBuffer&&type is IPointerTypeSymbol pointer){
            type=pointer.PointedAtType;
        }else{
        }
        if(IsFloating(type)||type.SpecialType is SpecialType.System_Decimal or SpecialType.System_DateTime||IsSystemType(type,"DateTimeOffset")||type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T){
            return true;
        }else if(type is INamedTypeSymbol{TypeKind:TypeKind.Struct} structure&&!IsScalar(type)&&depth<MaximumOverlapDepth){
            return Fields(structure).Any(field=>NeedsNormalization(field,depth+1));
        }else{
            return false;
        }
    }
    /// <summary>列の大きさの、確かに言える下限。すき間と、大きさの分からない型は少なく数える。重なっていない列を、重なっていると言わないため。</summary>
    private static int MinimumSize(IFieldSymbol field,int depth){
        if(field.IsFixedSizeBuffer&&field.Type is IPointerTypeSymbol pointer){
            return field.FixedSize*MinimumSize(pointer.PointedAtType,depth);
        }else{
            return MinimumSize(field.Type,depth);
        }
    }
    private static int MinimumSize(ITypeSymbol type,int depth){
        if(type is INamedTypeSymbol{EnumUnderlyingType:{} underlying}){
            return MinimumSize(underlying,depth);
        }else{
        }
        switch(type.SpecialType){
            case SpecialType.System_Char:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
                return 2;
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Single:
            case SpecialType.System_IntPtr:
            case SpecialType.System_UIntPtr:
                return 4;
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Double:
            case SpecialType.System_DateTime:
                return 8;
            case SpecialType.System_Decimal:
                return 16;
            default:
                break;
        }
        if(type.IsReferenceType){
            return 4;
        }else if(type is INamedTypeSymbol{TypeKind:TypeKind.Struct} structure&&!IsScalar(type)&&depth<MaximumOverlapDepth){
            var sum=0;
            var end=1;
            foreach(var field in Fields(structure)){
                var size=MinimumSize(field,depth+1);
                if(OffsetOf(field) is{} offset){
                    end=System.Math.Max(end,offset+size);
                }else{
                    sum+=size;
                }
            }
            return System.Math.Max(sum,end);
        }else{
            return 1;
        }
    }
    private sealed class UnusableColumn(string owner,string path,string type,string reason){
        internal string Type{get;}=type;
        internal string Description{
            get{
                var place=owner;
                if(path.StartsWith("[",System.StringComparison.Ordinal)){
                    place+=path+" ";
                }else if(path.Length>0){
                    place+="の列 "+path+" ";
                }else{
                }
                return place+"の型 "+this.Type+"："+reason;
            }
        }
    }
}
