using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
namespace Shared.Database.Generation;

/// <summary>
/// C# を書き出す先の DB。<see cref="Namespace"/> は DB の型の名前空間(無ければ空)、<see cref="DatabaseType"/> は <c>global::</c> で始まる DB の型の名前。
/// <see cref="RowTypeOf"/> は Relation の行型(<c>global::</c> で始まる名前)を返す。
/// </summary>
internal sealed record RelationalCSharpTarget(string Namespace,string DatabaseType,string ExtensionClass,Func<RelationalCatalogObject,string>RowTypeOf);

/// <summary>書き出した C#。訳せなかった定義は <see cref="Diagnostics"/> に入り、<see cref="Source"/> には入らない。</summary>
internal sealed record RelationalCSharpOutput(string Source,ImmutableArray<RelationalDiagnostic>Diagnostics,int MemberCount);

/// <summary>
/// 論理プランを C# のビュー・関数(読み取り入口への拡張メンバー)に訳す(言語仕様7章、連携設計の2)。
/// 集合の演算は拡張メソッドの書き方(<c>読み.商品.Where(…)</c>)で出す。FLinq が展開するのはこの書き方だけである。
/// 本体は式1つにし、FLinq が呼び出し側へ取り込めるようにする。
/// 段階3では、Relation をそのまま読む・<c>where</c>・<c>project</c>・ほかの定義の呼び出しだけを訳す。ほかの演算は REL0901。
/// </summary>
internal sealed class RelationalCSharpWriter{
    private const string SetType="global::Seamless.Collections.ISet";
    private static readonly HashSet<string>Keywords=new(StringComparer.Ordinal){
        "abstract","as","base","bool","break","byte","case","catch","char","checked","class","const","continue","decimal","default","delegate","do","double","else",
        "enum","event","explicit","extern","false","finally","fixed","float","for","foreach","goto","if","implicit","in","int","interface","internal","is","lock","long",
        "namespace","new","null","object","operator","out","override","params","private","protected","public","readonly","ref","return","sbyte","sealed","short",
        "sizeof","stackalloc","static","string","struct","switch","this","throw","true","try","typeof","uint","ulong","unchecked","unsafe","ushort","using","virtual",
        "void","volatile","while",
    };

    private readonly RelationalCSharpTarget target;
    private readonly Dictionary<string,RelationalBoundDeclaration>declarations=new(StringComparer.Ordinal);
    private readonly Dictionary<string,bool>emittable=new(StringComparer.Ordinal);
    private readonly List<RelationalDiagnostic>diagnostics=[];
    // 行型を置く名前空間(DB の名前空間からの相対)ごとの宣言。
    private readonly SortedDictionary<string,StringBuilder>rowTypes=new(StringComparer.Ordinal);
    // 読み取り入口の型(スキーマ)ごとの拡張メンバー。
    private readonly SortedDictionary<string,StringBuilder>members=new(StringComparer.Ordinal);
    private int memberCount;

    private RelationalCSharpWriter(RelationalCSharpTarget target,ImmutableArray<RelationalBoundDeclaration>declarations){
        this.target=target;
        foreach(var declaration in declarations){
            this.declarations[declaration.QualifiedName]=declaration;
        }
    }

    public static RelationalCSharpOutput Write(RelationalCSharpTarget target,ImmutableArray<RelationalBoundDeclaration>declarations){
        var writer=new RelationalCSharpWriter(target,declarations);
        foreach(var declaration in declarations){
            if(writer.IsEmittable(declaration)){
                writer.WriteDeclaration(declaration);
            }
        }
        return new RelationalCSharpOutput(writer.Render(),writer.diagnostics.ToImmutableArray(),writer.memberCount);
    }

    // 訳せるか。訳せない演算と、訳せない定義の呼び出しは REL0901(定義ごとに1つ)。
    private bool IsEmittable(RelationalBoundDeclaration declaration){
        if(this.emittable.TryGetValue(declaration.QualifiedName,out var known)){
            return known;
        }
        // 再帰は束縛で弾いてあるが、念のため途中の値を偽にしておく。
        this.emittable[declaration.QualifiedName]=false;
        var problem=this.FindUnsupported(declaration.Plan);
        if(problem is not null){
            this.diagnostics.Add(new RelationalDiagnostic("REL0901",problem.Value.Message,problem.Value.Span,declaration.Path));
            return false;
        }
        this.emittable[declaration.QualifiedName]=true;
        return true;
    }

    private (string Message,RelationalSpan Span)? FindUnsupported(RelationalPlan plan){
        switch(plan){
            case RelationalScanPlan:
                return null;
            case RelationalFilterPlan filter:
                return this.FindUnsupported(filter.Input);
            case RelationalProjectPlan project:
                return this.FindUnsupported(project.Input);
            case RelationalCallPlan call:
                if(!this.declarations.TryGetValue(RelationalCatalog.Qualify(call.Schema,call.Name),out var callee)||!this.IsEmittable(callee)){
                    return ("使っている定義 `"+RelationalCatalog.Qualify(call.Schema,call.Name)+"` を C# に訳せないので、この定義も訳せない",call.Span);
                }
                return null;
            default:
                return ("`"+OperationName(plan)+"` はまだ C# に訳せない(連携設計の段階4で作る)",plan.Span);
        }
    }

    private static string OperationName(RelationalPlan plan){
        switch(plan){
            case RelationalRenamePlan:
                return "rename";
            case RelationalJoinPlan:
                return "join";
            case RelationalSetPlan set:
                return set.Operator.ToString().ToLowerInvariant();
            case RelationalDividePlan:
                return "divide";
            case RelationalGroupPlan:
                return "group";
            case RelationalRecursivePlan:
            case RelationalRecursiveReferencePlan:
                return "rec";
            default:
                return plan.GetType().Name;
        }
    }

    private void WriteDeclaration(RelationalBoundDeclaration declaration){
        var names=new Names(declaration,this.ReaderName(declaration.Schema??""));
        var context=new Context(declaration,names,this.TopProject(declaration.Plan));
        var body=this.Emit(declaration.Plan,context);
        var builder=this.MembersOf(declaration.Schema);
        var result=SetType+"<"+this.ElementType(declaration.Plan,context)+">";
        builder.Append("#line ").Append(declaration.Span.Line.ToString(CultureInfo.InvariantCulture)).Append(" \"").Append(declaration.Path).Append("\"\n");
        builder.Append("        public ").Append(result).Append(' ').Append(Identifier(declaration.Name));
        if(declaration.IsFunction){
            builder.Append('(');
            builder.Append(string.Join(",",declaration.Parameters.Select(parameter=>parameter.Type.Name+" "+Identifier(parameter.Name))));
            builder.Append(')');
        }
        builder.Append("=>\n            ").Append(body).Append(";\n");
        builder.Append("#line default\n");
        this.memberCount++;
    }

    // where を飛ばして最初に出会う project。その行型が定義の結果の行型になる。
    private RelationalProjectPlan? TopProject(RelationalPlan plan){
        var current=plan;
        while(current is RelationalFilterPlan filter){
            current=filter.Input;
        }
        return current as RelationalProjectPlan;
    }

    private string ResultType(RelationalBoundDeclaration declaration){
        var context=new Context(declaration,new Names(declaration,this.ReaderName(declaration.Schema??"")),this.TopProject(declaration.Plan));
        return this.ElementType(declaration.Plan,context);
    }

    private string ElementType(RelationalPlan plan,Context context){
        switch(plan){
            case RelationalScanPlan scan:
                return this.target.RowTypeOf(scan.Relation);
            case RelationalFilterPlan filter:
                return this.ElementType(filter.Input,context);
            case RelationalCallPlan call:
                return this.ResultType(this.declarations[RelationalCatalog.Qualify(call.Schema,call.Name)]);
            case RelationalProjectPlan project:
                return this.RowTypeName(context.Declaration,this.ProjectSuffix(project,context));
            default:
                throw new InvalidOperationException("訳せない演算: "+plan.GetType().Name);
        }
    }

    // 定義の結果になる project は定義の名前の行型。途中の project は「名前_番号」の行型にする。
    private string ProjectSuffix(RelationalProjectPlan project,Context context){
        if(ReferenceEquals(project,context.TopProject)){
            return "";
        }
        if(!context.Intermediate.TryGetValue(project,out var number)){
            number=context.Intermediate.Count+1;
            context.Intermediate.Add(project,number);
        }
        return "_"+number.ToString(CultureInfo.InvariantCulture);
    }

    private string RowTypeName(RelationalBoundDeclaration declaration,string suffix){
        var space=this.RowNamespace(declaration);
        var prefix="global::";
        if(this.target.Namespace.Length>0){
            prefix+=this.target.Namespace+".";
        }
        return prefix+space+"."+Identifier(declaration.Name+suffix);
    }

    // 行型の名前空間(DB の名前空間からの相対)。ビューは Views、関数は Functions、スキーマがあればその下。
    private string RowNamespace(RelationalBoundDeclaration declaration){
        var space="Views";
        if(declaration.IsFunction){
            space="Functions";
        }
        if(!string.IsNullOrEmpty(declaration.Schema)){
            space+="."+string.Join(".",declaration.Schema!.Split('.').Select(Identifier));
        }
        return space;
    }

    private void DeclareRowType(RelationalBoundDeclaration declaration,string suffix,RelationalHeading heading,bool intermediate){
        var space=this.RowNamespace(declaration);
        if(!this.rowTypes.TryGetValue(space,out var builder)){
            builder=new StringBuilder();
            this.rowTypes.Add(space,builder);
        }
        if(intermediate){
            builder.Append("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");
        }
        builder.Append("    public readonly record struct ").Append(Identifier(declaration.Name+suffix)).Append('(');
        builder.Append(string.Join(",",heading.Columns.Select(column=>column.Type.Name+" "+Identifier(column.Name))));
        builder.Append(");\n");
    }

    private string Emit(RelationalPlan plan,Context context){
        switch(plan){
            case RelationalScanPlan scan:
                return this.Access(context,scan.Relation.Schema,scan.Relation.Name);
            case RelationalCallPlan call:{
                var access=this.Access(context,call.Schema,call.Name);
                var callee=this.declarations[RelationalCatalog.Qualify(call.Schema,call.Name)];
                if(!callee.IsFunction){
                    return access;
                }
                return access+"("+string.Join(",",call.Arguments.Select(argument=>this.Expression(argument,context,null)))+")";
            }
            case RelationalFilterPlan filter:{
                var input=this.Emit(filter.Input,context);
                return input+"\n                .Where("+this.Lambda(context,filter.Condition)+")";
            }
            case RelationalProjectPlan project:{
                var input=this.Emit(project.Input,context);
                var suffix=this.ProjectSuffix(project,context);
                this.DeclareRowType(context.Declaration,suffix,project.Heading,suffix.Length>0);
                var type=this.RowTypeName(context.Declaration,suffix);
                var usage=new Usage();
                var arguments=string.Join(",",project.Columns.Select(column=>this.Expression(column.Expression,context,usage)));
                return input+"\n                .Select("+LambdaHead(usage,context)+"new "+type+"("+arguments+"))";
            }
            default:
                throw new InvalidOperationException("訳せない演算: "+plan.GetType().Name);
        }
    }

    private string Lambda(Context context,RelationalBoundExpression body){
        var usage=new Usage();
        var text=this.Expression(body,context,usage);
        return LambdaHead(usage,context)+text;
    }

    // 引数を使わないラムダは static にして、捕捉を作らない。
    private static string LambdaHead(Usage usage,Context context){
        var head=context.Names.Row+"=>";
        if(!usage.Parameters){
            head="static "+head;
        }
        return head;
    }

    // 読み取り入口から物への道。同じスキーマならそのまま、違えばルートの入口から辿る。
    private string Access(Context context,string? schema,string name){
        var reader=context.Names.Reader;
        var own=context.Declaration.Schema??"";
        var other=schema??"";
        if(string.Equals(own,other,StringComparison.Ordinal)){
            return reader+"."+Identifier(name);
        }
        var path=reader;
        if(own.Length>0){
            path+=".Database";
        }
        if(other.Length>0){
            path+="."+string.Join(".",other.Split('.').Select(Identifier));
        }
        return path+"."+Identifier(name);
    }

    private string Expression(RelationalBoundExpression expression,Context context,Usage? usage){
        switch(expression){
            case RelationalBoundColumn column:
                return context.Names.Row+"."+Identifier(column.Name);
            case RelationalBoundParameter parameter:
                if(usage is not null){
                    usage.Parameters=true;
                }
                return Identifier(parameter.Name);
            case RelationalBoundLiteral literal:
                return Literal(literal);
            case RelationalBoundUnary unary:{
                var operand=this.Expression(unary.Operand,context,usage);
                if(unary.Operator==RelationalUnaryOperator.Not){
                    return "!("+operand+")";
                }
                if(IsInteger(unary.Type)){
                    return "checked(-("+operand+"))";
                }
                return "-("+operand+")";
            }
            case RelationalBoundBinary binary:
                return this.Binary(binary,context,usage);
            default:
                throw new InvalidOperationException("訳せない式: "+expression.GetType().Name);
        }
    }

    private string Binary(RelationalBoundBinary binary,Context context,Usage? usage){
        var left=this.Expression(binary.Left,context,usage);
        var right=this.Expression(binary.Right,context,usage);
        switch(binary.Operator){
            case RelationalBinaryOperator.Or:
                return "("+left+"||"+right+")";
            case RelationalBinaryOperator.And:
                return "("+left+"&&"+right+")";
            case RelationalBinaryOperator.Equal:
            case RelationalBinaryOperator.NotEqual:{
                var text="("+left+Symbol(binary.Operator)+right+")";
                // 演算子を持つとは限らない型(列挙型以外の構造体など)は、既定の等しさで比べる。
                if(binary.OperandType.Category==RelationalTypeCategory.Other){
                    text="global::System.Collections.Generic.EqualityComparer<"+binary.OperandType.Name+">.Default.Equals("+left+","+right+")";
                    if(binary.Operator==RelationalBinaryOperator.NotEqual){
                        text="!"+text;
                    }
                }
                return text;
            }
            case RelationalBinaryOperator.Add:
            case RelationalBinaryOperator.Subtract:
            case RelationalBinaryOperator.Multiply:
                // 整数のあふれは例外にする(言語仕様6.6)。decimal はもともと例外になる。
                if(IsInteger(binary.Type)){
                    return "checked("+left+Symbol(binary.Operator)+right+")";
                }
                return "("+left+Symbol(binary.Operator)+right+")";
            default:
                return "("+left+Symbol(binary.Operator)+right+")";
        }
    }

    private static bool IsInteger(RelationalType type)=>type.IsNumeric&&type.NumericRank<=2;

    private static string Symbol(RelationalBinaryOperator op){
        switch(op){
            case RelationalBinaryOperator.Equal:
                return "==";
            case RelationalBinaryOperator.NotEqual:
                return "!=";
            case RelationalBinaryOperator.Less:
                return "<";
            case RelationalBinaryOperator.LessOrEqual:
                return "<=";
            case RelationalBinaryOperator.Greater:
                return ">";
            case RelationalBinaryOperator.GreaterOrEqual:
                return ">=";
            case RelationalBinaryOperator.Add:
                return "+";
            case RelationalBinaryOperator.Subtract:
                return "-";
            case RelationalBinaryOperator.Multiply:
                return "*";
            case RelationalBinaryOperator.Divide:
                return "/";
            case RelationalBinaryOperator.Remainder:
                return "%";
            default:
                throw new InvalidOperationException("演算子: "+op);
        }
    }

    private static string Literal(RelationalBoundLiteral literal){
        switch(literal.Value){
            case bool value:
                if(value){
                    return "true";
                }
                return "false";
            case string value:
                return StringLiteral(value);
            case int value:
                return value.ToString(CultureInfo.InvariantCulture);
            case long value:
                return value.ToString(CultureInfo.InvariantCulture)+"L";
            case decimal value:
                return value.ToString(CultureInfo.InvariantCulture)+"m";
            case double value:
                return value.ToString("R",CultureInfo.InvariantCulture)+"d";
            default:
                throw new InvalidOperationException("リテラル: "+literal.Value.GetType().Name);
        }
    }

    private static string StringLiteral(string value){
        var builder=new StringBuilder("\"");
        foreach(var character in value){
            switch(character){
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\0':
                    builder.Append("\\0");
                    break;
                default:
                    if(char.IsControl(character)){
                        builder.Append("\\u").Append(((int)character).ToString("x4",CultureInfo.InvariantCulture));
                    }else{
                        builder.Append(character);
                    }
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    internal static string Identifier(string name){
        if(Keywords.Contains(name)){
            return "@"+name;
        }
        return name;
    }

    private StringBuilder MembersOf(string? schema){
        var key=schema??"";
        if(!this.members.TryGetValue(key,out var builder)){
            builder=new StringBuilder();
            this.members.Add(key,builder);
        }
        return builder;
    }

    private static string ReaderInterface(string schema){
        if(schema.Length==0){
            return "IReader";
        }
        return "I"+string.Concat(schema.Split('.'))+"Reader";
    }

    private string Render(){
        if(this.memberCount==0){
            return "";
        }
        var builder=new StringBuilder();
        builder.Append("// <auto-generated/>\n#nullable enable\nusing Seamless.Linq;\n");
        var outer="";
        if(this.target.Namespace.Length>0){
            outer=this.target.Namespace+".";
        }
        foreach(var pair in this.rowTypes){
            builder.Append("namespace ").Append(outer).Append(pair.Key).Append("{\n").Append(pair.Value).Append("}\n");
        }
        if(this.target.Namespace.Length>0){
            builder.Append("namespace ").Append(this.target.Namespace).Append("{\n");
        }
        builder.Append("public static partial class ").Append(Identifier(this.target.ExtensionClass)).Append("{\n");
        foreach(var pair in this.members){
            var reader=this.ReaderName(pair.Key);
            builder.Append("    extension(").Append(this.target.DatabaseType).Append('.').Append(ReaderInterface(pair.Key)).Append(' ').Append(reader).Append("){\n");
            builder.Append(pair.Value);
            builder.Append("    }\n");
        }
        builder.Append("}\n");
        if(this.target.Namespace.Length>0){
            builder.Append("}\n");
        }
        return builder.ToString();
    }

    // 1つの拡張ブロックの受け手の名前。そのブロックの定義の引数と重ならない名前にする。
    private string ReaderName(string schema){
        var taken=new HashSet<string>(StringComparer.Ordinal);
        foreach(var declaration in this.declarations.Values.Where(item=>string.Equals(item.Schema??"",schema,StringComparison.Ordinal))){
            foreach(var parameter in declaration.Parameters){
                taken.Add(parameter.Name);
            }
        }
        return Names.Pick("読み",taken);
    }

    /// <summary>定義の中で使う変数の名前(読み取り入口、行)。読み取り入口は拡張ブロックの受け手の名前。行は引数と受け手の名前に重ならないようにする。</summary>
    private sealed class Names{
        public Names(RelationalBoundDeclaration declaration,string reader){
            var taken=new HashSet<string>(StringComparer.Ordinal);
            foreach(var parameter in declaration.Parameters){
                taken.Add(parameter.Name);
            }
            this.Reader=reader;
            taken.Add(this.Reader);
            this.Row=Pick("行",taken);
        }

        public string Reader{get;}

        public string Row{get;}

        public static string Pick(string name,HashSet<string>taken){
            var result=name;
            while(taken.Contains(result)){
                result+="_";
            }
            return result;
        }
    }

    private sealed class Context(RelationalBoundDeclaration declaration,Names names,RelationalProjectPlan? topProject){
        public RelationalBoundDeclaration Declaration{get;}=declaration;
        public Names Names{get;}=names;
        public RelationalProjectPlan? TopProject{get;}=topProject;
        public Dictionary<RelationalProjectPlan,int>Intermediate{get;}=new(ReferenceComparer.Instance);
    }

    private sealed class Usage{
        public bool Parameters{get;set;}
    }

    private sealed class ReferenceComparer:IEqualityComparer<RelationalProjectPlan>{
        public static readonly ReferenceComparer Instance=new();
        public bool Equals(RelationalProjectPlan? x,RelationalProjectPlan? y)=>ReferenceEquals(x,y);
        public int GetHashCode(RelationalProjectPlan obj)=>System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
