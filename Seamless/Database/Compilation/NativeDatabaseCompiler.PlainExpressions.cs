using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using Shared.Database.Generation;

namespace Seamless.Database.Compilation;

/// <summary>
/// 普通の C# で書いた条件と計算を読み解く部分。
/// C# の条件は真か偽の2つ、SQL の条件は真・偽・不明の3つなので、C# で選ばれる行と SQL で選ばれる行が同じになる形にする。
/// </summary>
public sealed partial class NativeDatabaseCompiler{
    private sealed partial class Binding{
        // 「式 is {} 名前」で付けた名前と、その式。
        private readonly Dictionary<ISymbol,ExpressionSyntax> namedValues=new(SymbolEqualityComparer.Default);
        // いま読んでいる場所で、NULL ではないと分かっている式。
        private readonly List<ExpressionSyntax> notNull=[];

        // 条件の一部。Rejects は、その値が NULL の行を必ず選ばない式。Guard は「NULL ではない」を確かめるだけの式。
        private readonly record struct Test(NativeExpression Sql,ImmutableArray<ExpressionSyntax> Rejects,ExpressionSyntax? Guard=null);

        private static Unsupported Unwritable(string message,SyntaxNode node)=>new("NATIVE_UNSUPPORTED_EXPRESSION",message,node);

        // ---- 条件 ----
        /// <summary>C# の条件が true になる行だけを選ぶ SQL の条件。</summary>
        private NativeExpression Condition(ExpressionSyntax expression)=>this.ReadTest(expression,true).Sql;

        private NativeExpression ConditionLambda(ExpressionSyntax expression){
            if(expression is not LambdaExpressionSyntax{Body:ExpressionSyntax body} lambda){throw new Unsupported("NATIVE_UNSUPPORTED_LAMBDA","Expected an expression lambda.",expression);}
            if(Parameters(lambda).Length!=1){throw new Unsupported("NATIVE_UNSUPPORTED_LAMBDA","Indexed lambdas are unsupported.",lambda);}
            return this.WithRow(lambda,()=>this.Condition(body));
        }

        private ExpressionSyntax Plain(ExpressionSyntax value){
            while(true){
                switch(value){
                    case ParenthesizedExpressionSyntax parenthesized:value=parenthesized.Expression;continue;
                    case CheckedExpressionSyntax{RawKind:(int)SyntaxKind.CheckedExpression} guarded:value=guarded.Expression;continue;
                    case PostfixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.SuppressNullableWarningExpression} suppressed:value=suppressed.Operand;continue;
                    default:return value;
                }
            }
        }
        // 名前を付けた式は元の式に戻し、NULL 許容にするだけの変換を外す。
        private ExpressionSyntax Origin(ExpressionSyntax value){
            while(true){
                value=this.Plain(value);
                if(value is IdentifierNameSyntax&&this.Symbol(value) is ILocalSymbol local&&this.namedValues.TryGetValue(local,out var named)){value=named;continue;}
                if(value is CastExpressionSyntax cast&&this.ClrType(cast.Expression) is{} source&&this.ClrType(cast) is{} target
                    &&SymbolEqualityComparer.Default.Equals(UnwrapNullable(source),UnwrapNullable(target))){value=cast.Expression;continue;}
                return value;
            }
        }
        private ITypeSymbol? ClrType(ExpressionSyntax value)=>this.Model(value).GetTypeInfo(value,cancellationToken).Type;
        private SpecialType Special(ExpressionSyntax value)=>this.ClrType(value) is{} type?UnwrapNullable(type).SpecialType:SpecialType.None;
        // NULL かどうかが同じ式か。x.Item2?.Name.TrimEnd(' ') が NULL になるのは、x.Item2?.Name が NULL のとき。
        private bool SameValue(ExpressionSyntax left,ExpressionSyntax right){
            var (a,b)=(this.Origin(left),this.Origin(right));
            return SyntaxFactory.AreEquivalent(a,b)||(this.ChainedTrim(a)??this.ChainedTrim(b)) is not null&&Text(a)==Text(b);

            static string Text(ExpressionSyntax value)=>value.WithoutTrivia().ToString().Replace(".TrimEnd(' ')","",StringComparison.Ordinal);
        }
        private bool IsNullLiteral(ExpressionSyntax value){
            value=this.Plain(value);
            while(value is CastExpressionSyntax cast){value=this.Plain(cast.Expression);}
            return value.IsKind(SyntaxKind.NullLiteralExpression)||value.IsKind(SyntaxKind.DefaultLiteralExpression)&&this.MayHoldNull(value);
        }
        private bool MayHoldNull(ExpressionSyntax value)=>this.Model(value).GetTypeInfo(value,cancellationToken).ConvertedType is{} type
            &&(type.IsReferenceType||!SymbolEqualityComparer.Default.Equals(type,UnwrapNullable(type)));

        // この場所で、値が NULL になりうるか。はっきりしないものは、なりうるとみなす。
        private bool MayBeNull(ExpressionSyntax value){
            value=this.Plain(value);
            if(this.IsNullLiteral(value)){return true;}
            if(this.Model(value).GetConstantValue(value,cancellationToken).HasValue){return false;}
            if(this.notNull.Any(known=>this.SameValue(known,value))){return false;}
            if(value is IdentifierNameSyntax&&this.Symbol(value) is ILocalSymbol local&&this.namedValues.ContainsKey(local)){return false;}
            if(value is CastExpressionSyntax cast){return this.MayBeNull(cast.Expression);}
            if(value is ConditionalAccessExpressionSyntax access&&!this.MayBeNull(access.Expression)&&this.Last(access.WhenNotNull) is{} last
                &&this.ClrType(last) is{IsValueType:true} member&&SymbolEqualityComparer.Default.Equals(member,UnwrapNullable(member))){return false;}
            if(StrictText(value) is{} text){return this.MayBeNull(text);}
            if(value is ConditionalAccessExpressionSyntax chain&&Segments(chain.WhenNotNull).All(this.IsReadable)){return this.MayBeNull(chain.Expression);}
            if(value is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.CoalesceExpression} fallback){return this.MayBeNull(fallback.Left)&&this.MayBeNull(fallback.Right);}
            if(value is BinaryExpressionSyntax binary&&ArithmeticName(binary) is not null&&this.Special(value)!=SpecialType.System_String){return this.MayBeNull(binary.Left)||this.MayBeNull(binary.Right);}
            var info=this.Model(value).GetTypeInfo(value,cancellationToken);
            if(info.Type is null){return true;}
            // 文字を決まった長さにするだけの関数。値があれば、結果にも値がある。
            if(this.Function(value,"ConversionFunctions") is{Name:"FixedAnsi" or "FixedUnicode" or "Truncate" or "TruncateUnicode" or "TruncateAnsi",Arguments:[var whole,..]}){return this.MayBeNull(whole);}
            if(info.Type.IsValueType&&SymbolEqualityComparer.Default.Equals(info.Type,UnwrapNullable(info.Type))){return false;}
            return info.Nullability.FlowState!=NullableFlowState.NotNull;
        }
        private ExpressionSyntax Last(ExpressionSyntax value)=>value is ConditionalAccessExpressionSyntax inner?this.Last(inner.WhenNotNull):value;
        // 文字の後ろの空白を取る TrimEnd(' ')、固定長の文字を取り出す ToString() の、元の文字。
        private static ExpressionSyntax? StrictText(ExpressionSyntax value){
            // x.Item2?.Name.TrimEnd(' ') は、?. の後ろがひとまとまりになっているので、元の文字だけを書いた式が無い。
            return value is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"TrimEnd" or "ToString"} access}?access.Expression
                :value is ConditionalAccessExpressionSyntax{WhenNotNull:InvocationExpressionSyntax{Expression:MemberBindingExpressionSyntax{Name.Identifier.ValueText:"TrimEnd" or "ToString"}}} optional?optional.Expression:null;
        }
        // NULL なら結果も NULL になる、値の元。
        private IEnumerable<ExpressionSyntax> NullSources(ExpressionSyntax value){
            while(true){
                value=this.Origin(value);
                yield return value;
                // 日付.AddDays(数) は、数が NULL のときも NULL になる。
                foreach(var part in Segments(value).Where(node=>this.IsDateAddition(node)).SelectMany(node=>this.NullSources(((InvocationExpressionSyntax)node).ArgumentList.Arguments[0].Expression))){yield return part;}
                if(value is CastExpressionSyntax cast){value=cast.Expression;}
                else if(StrictText(value) is{} text){value=text;}
                else if(this.ValueCall(value) is{} applied){value=applied.Value;}
                else if(Receiver(value) is{} receiver&&this.IsReadable(value)){value=receiver;}
                else if(value is ConditionalAccessExpressionSyntax access){value=access.Expression;}
                else if(this.RoundCall(value) is{} round){value=round.Value;}
                else if(value is BinaryExpressionSyntax binary&&ArithmeticName(binary) is not null&&this.Special(value)!=SpecialType.System_String){
                    foreach(var part in this.NullSources(binary.Left)){yield return part;}
                    value=binary.Right;
                }else if(value is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.AddExpression} text1&&this.IsText(text1)&&!this.MayBeNull(text1.Left)&&!this.MayBeNull(text1.Right)){
                    // どれも NULL でないと確かめた文字をつなぐ式。SQL の + は、どれかが NULL なら NULL になる。
                    foreach(var part in this.NullSources(text1.Left)){yield return part;}
                    value=text1.Right;
                }else{yield break;}
            }
        }

        private static ExpressionSyntax? Receiver(ExpressionSyntax value)=>value switch{
            InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax call}=>call.Expression,MemberAccessExpressionSyntax member=>member.Expression,_=>null
        };
        private bool IsDateAddition(ExpressionSyntax node)=>node is InvocationExpressionSyntax{ArgumentList.Arguments.Count:1}&&this.Symbol(node) is IMethodSymbol{IsStatic:false,Name:"AddYears" or "AddMonths" or "AddDays" or "AddHours" or "AddMinutes" or "AddSeconds"} method
            &&method.ContainingType.ToDisplayString() is "System.DateTime" or "System.DateOnly";
        // 値を1つ受け取る .NET の関数と、同じ答えになる SQL の関数。
        private (string Name,ExpressionSyntax Value)? ValueCall(ExpressionSyntax value)=>
            value is InvocationExpressionSyntax{ArgumentList.Arguments:[{Expression:var input}]} call&&this.Symbol(call) is IMethodSymbol{IsStatic:true} method?(method.ContainingType.ToDisplayString(),method.Name) switch{
                ("System.Math","Abs")=>("ABS",input),("System.Math","Floor")=>("FLOOR",input),("System.Math","Ceiling")=>("CEILING",input),
                ("System.DateOnly","FromDateTime")=>("",input),_=>null
            }:null;

        private Test ReadTest(ExpressionSyntax expression,bool truth){
            expression=this.Plain(expression);
            if(this.Model(expression).GetConstantValue(expression,cancellationToken) is{HasValue:true,Value:bool constant}){return new(Always(constant==truth),[]);}
            switch(expression){
                case PrefixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.LogicalNotExpression} not when this.IsPlainBool(not.Operand):return this.ReadTest(not.Operand,!truth);
                case BinaryExpressionSyntax{RawKind:(int)SyntaxKind.LogicalAndExpression or (int)SyntaxKind.LogicalOrExpression
                    or (int)SyntaxKind.BitwiseAndExpression or (int)SyntaxKind.BitwiseOrExpression} logical when this.IsPlainBool(logical.Left)&&this.IsPlainBool(logical.Right):{
                    var parts=new List<(ExpressionSyntax,bool)>();
                    var and=IsAnd(logical)==truth;
                    Flatten(logical,truth);
                    return this.Joined(and,parts);

                    void Flatten(ExpressionSyntax value,bool wanted){
                        value=this.Plain(value);
                        while(value is PrefixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.LogicalNotExpression} not&&this.IsPlainBool(not.Operand)){(value,wanted)=(this.Plain(not.Operand),!wanted);}
                        if(value is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.LogicalAndExpression or (int)SyntaxKind.LogicalOrExpression
                            or (int)SyntaxKind.BitwiseAndExpression or (int)SyntaxKind.BitwiseOrExpression} inner&&IsAnd(inner)==wanted==and&&this.IsPlainBool(inner.Left)&&this.IsPlainBool(inner.Right)){
                            Flatten(inner.Left,wanted);
                            Flatten(inner.Right,wanted);
                        }else{parts.Add((value,wanted));}
                    }
                }
                case IsPatternExpressionSyntax pattern when this.NullPattern(pattern) is{} exists:return this.NullTest(pattern.Expression,exists==truth);
                case MemberAccessExpressionSyntax{Name.Identifier.ValueText:"HasValue"} access when this.Symbol(access) is IPropertySymbol{ContainingType.OriginalDefinition.SpecialType:SpecialType.System_Nullable_T}:
                    return this.NullTest(access.Expression,truth);
                case BinaryExpressionSyntax comparison when Comparison(comparison) is{} operation:
                    if(operation is "==" or "!="){
                        if(this.IsNullLiteral(comparison.Right)){return this.NullTest(comparison.Left,(operation=="!=")==truth);}
                        if(this.IsNullLiteral(comparison.Left)){return this.NullTest(comparison.Right,(operation=="!=")==truth);}
                        if(this.Special(comparison.Left)==SpecialType.System_Boolean||this.IsBit(comparison.Left)){
                            if(this.ConstantOf(comparison.Right) is bool right){return this.Flag(comparison.Left,right,(operation=="==")==truth);}
                            if(this.ConstantOf(comparison.Left) is bool left){return this.Flag(comparison.Right,left,(operation=="==")==truth);}
                        }
                    }
                    return this.Compare(operation,comparison,truth);
            }
            return this.Flag(expression,true,truth);
        }
        private static bool IsAnd(BinaryExpressionSyntax logical)=>logical.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.BitwiseAndExpression;
        private static NativeBinaryExpression Always(bool value)=>new("=",new NativeConstantExpression(1),new NativeConstantExpression(value?1:0)){UsesSqlNullSemantics=true};
        private static string? Comparison(BinaryExpressionSyntax value)=>value.Kind() switch{
            SyntaxKind.EqualsExpression=>"==",SyntaxKind.NotEqualsExpression=>"!=",SyntaxKind.LessThanExpression=>"<",SyntaxKind.LessThanOrEqualExpression=>"<=",
            SyntaxKind.GreaterThanExpression=>">",SyntaxKind.GreaterThanOrEqualExpression=>">=",_=>null
        };
        // bool? ではなく bool の式。
        private bool IsPlainBool(ExpressionSyntax value)=>this.ClrType(value)?.SpecialType==SpecialType.System_Boolean;
        private bool IsBit(ExpressionSyntax value)=>this.ClrType(value) is{} type&&UnwrapNullable(type).ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit";
        // is null は false、is not null と is {} は true。is {} 名前 なら、名前も覚える。
        private bool? NullPattern(IsPatternExpressionSyntax pattern){
            switch(pattern.Pattern){
                case ConstantPatternSyntax{Expression:LiteralExpressionSyntax{RawKind:(int)SyntaxKind.NullLiteralExpression}}:return false;
                case UnaryPatternSyntax{RawKind:(int)SyntaxKind.NotPattern,Pattern:ConstantPatternSyntax{Expression:LiteralExpressionSyntax{RawKind:(int)SyntaxKind.NullLiteralExpression}}}:return true;
                case RecursivePatternSyntax{Type:null,PositionalPatternClause:null,PropertyPatternClause.Subpatterns.Count:0} exists:
                    if(exists.Designation is SingleVariableDesignationSyntax name&&this.Model(name).GetDeclaredSymbol(name,cancellationToken) is{} symbol){this.namedValues[symbol]=pattern.Expression;}
                    return true;
                default:return null;
            }
        }
        private Test NullTest(ExpressionSyntax value,bool exists){
            var native=this.Expression(value);
            return new(new NativeBinaryExpression(exists?"!=":"==",native,new NativeConstantExpression(null)),[],exists?value:null);
        }

        // AND と OR。先に NULL を調べた式は、同じ並びのほかの条件では NULL にならない。
        private Test Joined(bool and,List<(ExpressionSyntax Value,bool Wanted)> parts){
            var known=this.notNull.Count;
            foreach(var (value,wanted) in parts){
                // OR では「NULL である」の残りが、NULL ではない場合になる。
                if(this.TestedForNull(value) is var (tested,exists)&&exists==(wanted==and)){this.notNull.Add(tested);}
            }
            try{
                var tests=parts.Select(part=>{
                    // 調べる式そのものは、まだ NULL ではないと決まっていない。
                    if(this.TestedForNull(part.Value) is null){return this.ReadTest(part.Value,part.Wanted);}
                    var held=this.notNull.ToArray();
                    this.notNull.RemoveRange(known,this.notNull.Count-known);
                    try{return this.ReadTest(part.Value,part.Wanted);}finally{
                        this.notNull.Clear();
                        this.notNull.AddRange(held);
                    }
                }).ToList();
                if(and){
                    // ほかの条件が NULL の行を選ばないなら、NULL の確認は要らない。
                    tests=tests.Where((test,index)=>test.Guard is not{} guard
                        ||!tests.Where((_,other)=>other!=index).Any(other=>other.Rejects.Any(rejected=>this.SameValue(rejected,guard)))).ToList();
                }
                return new(tests.Select(static test=>test.Sql).Aggregate((left,right)=>new NativeBinaryExpression(and?"&&":"||",left,right)),
                    and?[..tests.SelectMany(static test=>test.Rejects)]:[]);
            }finally{this.notNull.RemoveRange(known,this.notNull.Count-known);}
        }
        // その条件が NULL を調べるだけのものなら、調べる式と、「NULL ではない」を調べているか。
        private (ExpressionSyntax Value,bool Exists)? TestedForNull(ExpressionSyntax expression){
            expression=this.Plain(expression);
            switch(expression){
                case IsPatternExpressionSyntax pattern when this.NullPattern(pattern) is{} exists:return(pattern.Expression,exists);
                case MemberAccessExpressionSyntax{Name.Identifier.ValueText:"HasValue"} access when this.Symbol(access) is IPropertySymbol{ContainingType.OriginalDefinition.SpecialType:SpecialType.System_Nullable_T}:return(access.Expression,true);
                case BinaryExpressionSyntax{RawKind:(int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression} comparison:
                    var found=comparison.IsKind(SyntaxKind.NotEqualsExpression);
                    return this.IsNullLiteral(comparison.Right)?(comparison.Left,found):this.IsNullLiteral(comparison.Left)?(comparison.Right,found):null;
                default:return null;
            }
        }

        // 値が bool の式と、true・false の比較。equal は == か !=。
        private Test Flag(ExpressionSyntax value,bool expected,bool equal){
            if(this.IsPlainBool(value)&&this.Plain(value) is PrefixUnaryExpressionSyntax or BinaryExpressionSyntax or IsPatternExpressionSyntax){return this.ReadTest(value,expected==equal);}
            var native=this.Expression(value);
            if(IsPredicate(native)){
                var sql=expected?native:new NativeUnaryExpression("!",native);
                if(equal){return new(sql,[]);}
                return this.MayBeNull(value)?new(new NativeBinaryExpression("=",new NativeSqlOperator("Case",[sql,new NativeConstantExpression(0),new NativeConstantExpression(1)]),
                    new NativeConstantExpression(1)){UsesSqlNullSemantics=true},[]):new(expected?new NativeUnaryExpression("!",native):native,[]);
            }
            var nullable=this.MayBeNull(value);
            var match=new NativeBinaryExpression("==",native,new NativeConstantExpression(expected==equal));
            return !equal&&nullable?new(new NativeBinaryExpression("||",match,new NativeBinaryExpression("==",native,new NativeConstantExpression(null))),[])
                :new(match,nullable?[..this.NullSources(value)]:[]);
        }
        private static bool IsPredicate(NativeExpression value)=>value switch{
            NativeBinaryExpression{Operator:"=" or "<>" or "==" or "!=" or "<" or "<=" or ">" or ">=" or "&&" or "||"}=>true,
            NativeUnaryExpression{Operator:"!"}=>true,
            NativeSqlOperator{Operator:"IsNull" or "Exists" or "Like" or "AnsiLike" or "InQuery" or "VariantUnicodeEqual"}=>true,
            _=>false
        };
        private static string Opposite(string operation)=>operation switch{"=="=>"!=","!="=>"==","<"=>">=","<="=>">",">"=>"<=",_=>"<"};

        private Test Compare(string operation,BinaryExpressionSyntax comparison,bool truth){
            var (left,right)=(comparison.Left,comparison.Right);
            if(this.TextCompare(comparison) is{} text){return this.Compared(text.Operation,text.Left,text.Right,truth,text.Rule,text.IgnoresTrailingSpaces);}
            if(this.IsText(left)||this.IsText(right)){
                if(operation is not("==" or "!=")){throw new Unsupported("NATIVE_UNSUPPORTED_TEXT_OPERATOR","Only ordinal text equality is supported at this stage.",comparison);}
                // C# の文字の == は、1文字ずつ同じかを見る。NULL どうしは等しい。
                return new(new NativeBinaryExpression(truth?operation:Opposite(operation),this.Expression(left),this.Expression(right)){OrdinalText=true},[]);
            }
            return this.Compared(operation,left,right,truth,null,false);
        }
        private bool IsText(ExpressionSyntax value)=>this.ClrType(value) is{} type&&type.SpecialType==SpecialType.System_String;

        // C# で選ばれる行と、同じ行を選ぶ比較。NULL のときに C# が真になる場合だけ、NULL の条件を足す。
        private Test Compared(string operation,ExpressionSyntax left,ExpressionSyntax right,bool truth,TextRule? rule,bool ignoresTrailingSpaces){
            var (nullableLeft,nullableRight)=(this.MayBeNull(left),this.MayBeNull(right));
            var a=this.ComparedValue(left,right);
            var b=this.ComparedValue(right,left);
            NativeExpression sql=new NativeBinaryExpression(truth?operation:Opposite(operation),a,b){
                Text=rule is null?null:new(this.ComparisonCollation(rule,left,right),ignoresTrailingSpaces),UsesSqlNullSemantics=rule is not null
            };
            var both=nullableLeft&&nullableRight&&Holds(0);
            var onlyLeft=nullableLeft&&Holds(-1);
            var onlyRight=nullableRight&&Holds(1);
            foreach(var part in (both,onlyLeft,onlyRight) switch{
                (false,false,false)=>(NativeExpression[])[],
                (true,true,true)=>[Null(a),Null(b)],
                (true,true,false)=>[Null(a)],
                (true,false,true)=>[Null(b)],
                (true,false,false)=>[And(Null(a),Null(b))],
                (false,var first,var second)=>[..first?new[]{nullableRight?And(Null(a),Exists(b)):Null(a)}:[],..second?new[]{nullableLeft?And(Exists(a),Null(b)):Null(b)}:[]]
            }){sql=new NativeBinaryExpression("||",sql,part);}
            return new(sql,both||onlyLeft||onlyRight?[]:[..this.NullSources(left),..this.NullSources(right)]);

            // 左右のどちらか(-1 は左、1 は右)または両方(0)が NULL のとき、C# の比較が求める答えになるか。
            bool Holds(int order)=>truth==(rule is not null?operation switch{"=="=>order==0,"!="=>order!=0,"<"=>order<0,"<="=>order<=0,">"=>order>0,_=>order>=0}
                :operation=="!="?order!=0:operation=="=="&&order==0);
            static NativeBinaryExpression Null(NativeExpression value)=>new("==",value,new NativeConstantExpression(null));
            static NativeBinaryExpression Exists(NativeExpression value)=>new("!=",value,new NativeConstantExpression(null));
            static NativeBinaryExpression And(NativeExpression first,NativeExpression second)=>new("&&",first,second);
        }
        // 日付の定数は、比べる相手の型に合わせる。
        private NativeExpression ComparedValue(ExpressionSyntax value,ExpressionSyntax other)=>
            this.DateConstant(this.Origin(value),this.TypeOf(other) is{} type&&SqlTypeRules.IsTemporal(type)?type:null,compared:true)
                // 日付の列は、時刻のある値とそのまま比べられる。
                ??(this.Expression(value) is var read&&read is NativeSqlConversion{Type:"datetime2(7)",Operand:var day}&&this.IsDayStart(value)?day:read);
        /// <summary>DateOnly の値を、その日の午前0時の DateTime にした式か。</summary>
        private bool IsDayStart(ExpressionSyntax value){
            value=this.Origin(value);
            if(value is ConditionalAccessExpressionSyntax access){value=access.WhenNotNull;}
            return value is InvocationExpressionSyntax&&this.Symbol(value) is IMethodSymbol{Name:"ToDateTime",ContainingType:var owner}&&owner.ToDisplayString()=="System.DateOnly";
        }

        // ---- 文字の比較 ----
        /// <summary>文字の比べ方。Name は DB の既定なら null、列ごとの決まりなら照合順序の名前、文字コードの順なら空。</summary>
        private sealed record TextRule(string? Name);
        private static bool IsTextRules(INamedTypeSymbol type)=>type.Name==TextRuleSource.Name||type.ContainingType?.Name==TextRuleSource.Name;
        private (string Operation,ExpressionSyntax Left,ExpressionSyntax Right,TextRule Rule,bool IgnoresTrailingSpaces)? TextCompare(BinaryExpressionSyntax comparison){
            var operation=Comparison(comparison)!;
            var (call,zero)=(this.Plain(comparison.Left),comparison.Right);
            if(call is not InvocationExpressionSyntax){
                (call,zero)=(this.Plain(comparison.Right),comparison.Left);
                operation=operation switch{"<"=>">","<="=>">=",">"=>"<",">="=>"<=",_=>operation};
            }
            if(call is not InvocationExpressionSyntax{ArgumentList.Arguments:var arguments} invocation||this.Symbol(invocation) is not IMethodSymbol{IsStatic:true,Name:"Compare" or "CompareOrdinal"} method
                ||method.ContainingType.SpecialType!=SpecialType.System_String&&!IsTextRules(method.ContainingType)){return null;}
            if(this.ConstantOf(zero) is not 0){throw Unwritable("文字の比較の結果は、0 と比べてください。",comparison);}
            TextRule rule;
            if(method.Name=="CompareOrdinal"&&arguments.Count==2){rule=new("");}
            else if(IsTextRules(method.ContainingType)){rule=new(method.ContainingType.Name==TextRuleSource.Name?null:method.ContainingType.Name);}
            else if(method.Name=="Compare"&&arguments is [_,_,{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Culture"} culture},{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Options"} options}]
                &&this.Symbol(culture.Expression) is INamedTypeSymbol{IsStatic:true} rules&&SymbolEqualityComparer.Default.Equals(rules,this.Symbol(options.Expression))
                &&IsTextRules(rules)){
                rule=new(rules.Name==TextRuleSource.Name?null:rules.Name);
            }else{throw Unwritable("文字の比較には、DB の比べ方(TextRules.Culture と TextRules.Options)を渡してください。渡さないと、実行する PC の設定で結果が変わります。",invocation);}
            var left=Trimmed(arguments[0].Expression);
            var right=Trimmed(arguments[1].Expression);
            // 片方だけの TrimEnd は、比べた答えに効くので残す。
            if(!left.IsTrimmed||!right.IsTrimmed){return(operation,this.Plain(arguments[0].Expression),this.Plain(arguments[1].Expression),rule,false);}
            foreach(var chained in new[]{left.Chained,right.Chained}.OfType<ExpressionSyntax>()){this.comparedTexts.Add(chained);}
            return(operation,left.Value,right.Value,rule,true);

            (ExpressionSyntax Value,bool IsTrimmed,ExpressionSyntax? Chained) Trimmed(ExpressionSyntax value){
                value=this.Plain(value);
                if(this.ConstantOf(value) is string constant){return(value,!constant.EndsWith(' '),null);}
                // 名前を付けた値は、付けた元の式が TrimEnd なら、後ろに空白が無い。
                if(value is IdentifierNameSyntax&&this.Symbol(value) is ILocalSymbol local&&this.namedValues.TryGetValue(local,out var named)){return(value,Trimmed(named).IsTrimmed,null);}
                var trim=value switch{
                    InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} direct=>(direct,access.Expression),
                    ConditionalAccessExpressionSyntax{WhenNotNull:InvocationExpressionSyntax{Expression:MemberBindingExpressionSyntax} optional} access=>(optional,access.Expression),
                    _=>((InvocationExpressionSyntax?)null,value)
                };
                if(trim.Item1 is{ArgumentList.Arguments:[var space]} invoked&&this.Symbol(invoked) is IMethodSymbol{Name:"TrimEnd",ContainingType.SpecialType:SpecialType.System_String}
                    &&this.ConstantOf(space.Expression) is ' '){return(trim.Item2,true,null);}
                return this.ChainedTrim(value) is{} chained?(value,true,chained):(value,false,null);
            }
        }
        // x.Item2?.Name.TrimEnd(' ') は、?. の後ろに続けて書いてある。TrimEnd を除いた部分だけを読めるように、式を作り直さずに場所を返す。
        private ExpressionSyntax? ChainedTrim(ExpressionSyntax value)=>value is ConditionalAccessExpressionSyntax{WhenNotNull:var chain} access
            &&this.Last(chain) is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"TrimEnd"},ArgumentList.Arguments:[var space]}
            &&this.ConstantOf(space.Expression) is ' '?access:null;

        // 式の中の列に決まっている照合順序と違うときだけ、比べ方を書く。
        private string? ComparisonCollation(TextRule rule,ExpressionSyntax left,ExpressionSyntax right){
            var natural=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 途中で付けた名前が指す式も読む。同じ名前は1回だけ読む。
            var names=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var sides=new Queue<ExpressionSyntax>([left,right]);
            while(sides.TryDequeue(out var side)){
                foreach(var name in side.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()){
                    if(this.Symbol(name) is not(IPropertySymbol or IFieldSymbol) and not ILocalSymbol||this.Symbol(name) is not{} symbol){continue;}
                    if(symbol is ILocalSymbol local){
                        if(this.namedValues.TryGetValue(local,out var named)&&names.Add(local)){sides.Enqueue(named);}
                        continue;
                    }
                    var type=symbol switch{IPropertySymbol property=>property.Type,IFieldSymbol field=>field.Type,_=>null};
                    if(type is null||type.SpecialType!=SpecialType.System_String){continue;}
                    // 途中の行の値は、元の列の照合順序をここから調べられない。
                    natural.Add(symbol is IFieldSymbol{ContainingType.IsTupleType:true}&&this.HasColumnCollations?"?":SqlColumnDeclarations.Read(symbol,compilation)?.Collation??"");
                }
            }
            if(rule.Name==""){return natural.Count!=0&&natural.All(static name=>name.EndsWith("_BIN2",StringComparison.OrdinalIgnoreCase)||name.EndsWith("_BIN",StringComparison.OrdinalIgnoreCase))?null:"Latin1_General_100_BIN2";}
            var wanted=rule.Name??"";
            if(natural.Count==0?wanted.Length==0:natural.All(name=>name.Equals(wanted,StringComparison.OrdinalIgnoreCase))){return null;}
            return rule.Name??"DATABASE_DEFAULT";
        }
        private bool? hasColumnCollations;
        private bool HasColumnCollations=>this.hasColumnCollations??=this.columns.Keys.Any(column=>SqlColumnDeclarations.Read(column,compilation)?.Collation is not null);

        // ---- 値 ----
        /// <summary>普通の C# の計算と条件。ここで扱わない式は null を返し、今までの読み解きに任せる。</summary>
        private NativeExpression? PlainExpression(ExpressionSyntax expression){
            switch(expression){
                case CheckedExpressionSyntax{RawKind:(int)SyntaxKind.CheckedExpression} guarded:return this.Expression(guarded.Expression);
                case IdentifierNameSyntax when this.Symbol(expression) is ILocalSymbol local&&this.namedValues.TryGetValue(local,out var named):return this.Expression(named);
                case ConditionalExpressionSyntax conditional:return this.Conditional(conditional);
                case BinaryExpressionSyntax binary when ArithmeticName(binary) is not null:return this.Arithmetic(binary,null);
                case BinaryExpressionSyntax binary when IsLogical(binary)||Comparison(binary) is not null:return this.BooleanValue(expression);
                case PrefixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.LogicalNotExpression} not when this.IsPlainBool(not.Operand):return this.BooleanValue(expression);
                case IsPatternExpressionSyntax pattern when this.NullPattern(pattern) is not null:return this.BooleanValue(expression);
                case PrefixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.UnaryMinusExpression} minus when this.Special(minus) is SpecialType.System_Int32 or SpecialType.System_Int64:
                    if(Width(this.Special(minus.Operand)) is 1 or 2){return new NativeUnaryExpression("-",To("int",this.Expression(minus.Operand)));}
                    this.RequireChecked(minus);
                    return new NativeUnaryExpression("-",this.Expression(minus.Operand));
                case CastExpressionSyntax cast:return this.PlainCast(cast);
                case InvocationExpressionSyntax rows when this.LinqAggregate(rows) is{} total:return total;
                case InvocationExpressionSyntax when this.ValueCall(expression) is var (function,input):
                    return function.Length==0?To("date",this.Expression(input)):Call(function,this.Expression(input));
                case InvocationExpressionSyntax or MemberAccessExpressionSyntax when Receiver(expression) is{} receiver&&this.IsReadable(expression):
                    return this.Part(this.Expression(receiver),expression);
                case InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax:
                    if(this.RoundCall(expression) is{} round){return this.RoundedAverage(expression,round)??this.Round(round.Value,round.Digits,round.Truncates);}
                    if(this.Function(expression,"SqlArithmetic") is{Name:"Fit",Arguments:[var fit,var precision,var scale]}&&this.Plain(fit) is BinaryExpressionSyntax fitted&&ArithmeticName(fitted) is not null
                        &&this.ConstantOf(precision) is int p&&this.ConstantOf(scale) is int s){return this.Arithmetic(fitted,SqlTypeRules.Decimal(p,s));}
                    return this.DateConstant(expression,null)??this.TickConstant(expression);
                case MemberAccessExpressionSyntax when this.ClockName(expression) is{} clock:{
                    var now=Call(clock.Function);
                    this.naturalTypes[now]=clock.Type;
                    return now;
                }
                case MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Value"} value when this.Symbol(value) is IPropertySymbol{ContainingType.OriginalDefinition.SpecialType:SpecialType.System_Nullable_T}
                    &&!this.MayBeNull(value.Expression):return this.Expression(value.Expression);
                case ConditionalAccessExpressionSyntax access:return this.Optional(access);
                default:return null;
            }
        }
        private static bool IsLogical(BinaryExpressionSyntax value)=>value.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression;
        private NativeExpression BooleanValue(ExpressionSyntax expression){
            // bit の値をそのまま true と比べただけなら、その値。
            if(this.Plain(expression) is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.EqualsExpression} same&&this.ConstantOf(same.Right) is true&&!this.MayBeNull(same.Left)
                &&this.Expression(same.Left) is var value&&!IsPredicate(value)){return value;}
            return new NativeSqlOperator("BooleanValue",[this.Condition(expression)]);
        }
        private bool IsDate(ExpressionSyntax value)=>this.ClrType(value) is{} type&&UnwrapNullable(type).ToDisplayString() is "System.DateTime" or "System.DateOnly";

        // 値 is {} v ? 本体 : null は、本体が NULL をそのまま NULL にする計算なら、本体だけで同じ結果になる。
        private NativeExpression Conditional(ConditionalExpressionSyntax conditional){
            if(this.IsNullLiteral(conditional.WhenFalse)&&Exists(conditional.Condition) is{} tested){
                var before=this.notNull.Count;
                this.notNull.AddRange(tested);
                try{
                    var sources=this.NullSources(conditional.WhenTrue).ToArray();
                    if(tested.All(item=>sources.Any(source=>this.SameValue(source,item)))){return this.Expression(conditional.WhenTrue);}
                }finally{this.notNull.RemoveRange(before,this.notNull.Count-before);}
            }
            var condition=this.Condition(conditional.Condition);
            // 条件で確かめた値は、選ばれた側では NULL にならない。
            var known=this.notNull.Count;
            this.notNull.AddRange(Known(conditional.Condition,true));
            NativeExpression then;
            try{then=this.CaseValue(conditional.WhenTrue);}finally{this.notNull.RemoveRange(known,this.notNull.Count-known);}
            this.notNull.AddRange(Known(conditional.Condition,false));
            try{return new NativeSqlOperator("Case",[condition,then,this.CaseValue(conditional.WhenFalse)]);}finally{this.notNull.RemoveRange(known,this.notNull.Count-known);}

            // 「NULL ではない」を && でつないだだけの条件なら、確かめた式。
            ExpressionSyntax[]? Exists(ExpressionSyntax value){
                value=this.Plain(value);
                if(this.TestedForNull(value) is{Exists:true} test){return[test.Value];}
                return value is BinaryExpressionSyntax logical&&IsLogical(logical)&&IsAnd(logical)&&Exists(logical.Left) is{} left&&Exists(logical.Right) is{} right?[..left,..right]:null;
            }
            IEnumerable<ExpressionSyntax> Known(ExpressionSyntax value,bool truth){
                value=this.Plain(value);
                if(this.TestedForNull(value) is var (item,exists)){return exists==truth?[item]:[];}
                return value is BinaryExpressionSyntax logical&&IsLogical(logical)&&IsAnd(logical)==truth?Known(logical.Left,truth).Concat(Known(logical.Right,truth)):[];
            }
        }

        // x.Item2?.Name.TrimEnd(' ') のような式を、?. の前の式と、後ろに続く1つずつの読み取りに分ける。
        private static List<ExpressionSyntax> Segments(ExpressionSyntax chain)=>chain switch{
            MemberAccessExpressionSyntax member=>[..Segments(member.Expression),member],
            InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax member} call=>[..Segments(member.Expression),call],
            ConditionalAccessExpressionSyntax access=>[..Segments(access.Expression),..Segments(access.WhenNotNull)],
            _=>[chain]
        };
        // ?. の前から続く部分が、行の中の列を表すなら、その列と、列の後ろの読み取り。
        private (NativeColumnExpression Column,ExpressionSyntax[] After)? ChainedColumn(ConditionalAccessExpressionSyntax access){
            var receiver=this.Plain(access.Expression);
            if(receiver is not MemberAccessExpressionSyntax||this.Symbol(receiver) is not IFieldSymbol{ContainingType.IsTupleType:true}||!this.TryColumnPath(receiver,out var path,out var row)){return null;}
            if(this.ClrType(receiver) is{} type&&(UnwrapNullable(type).SpecialType!=SpecialType.None||this.IsDate(receiver))){return null;}
            var nodes=Segments(access.WhenNotNull);
            for(var index=0;index<nodes.Count;index++){
                if(nodes[index] is not(MemberBindingExpressionSyntax or MemberAccessExpressionSyntax)||this.Symbol(nodes[index]) is not{} symbol||symbol is not(IPropertySymbol or IFieldSymbol)){return null;}
                path+="."+this.ColumnName(symbol);
                if(symbol is not IFieldSymbol{ContainingType.IsTupleType:true,Type:INamedTypeSymbol{} item}||UnwrapNullable(item).SpecialType!=SpecialType.None){return(this.RowColumn(path,row),[..nodes.Skip(index+1)]);}
            }
            return null;
        }
        // 値があるときだけ続きを読む式。SQL の関数は、NULL を渡すと NULL を返す。
        private NativeExpression? Optional(ConditionalAccessExpressionSyntax access){
            NativeExpression value;
            ExpressionSyntax[] rest;
            if(this.ChainedColumn(access) is var (column,after)){(value,rest)=(column,after);}
            else{
                rest=[..Segments(access.WhenNotNull)];
                if(this.procedureWindow is not null&&this.IsWindowMember(access.Expression,"Error")||rest.Any(node=>!this.IsReadable(node))){return null;}
                value=this.Expression(access.Expression);
            }
            if(this.comparedTexts.Contains(access)){rest=rest[..^1];}
            foreach(var node in rest){value=this.Part(value,node)??throw Unwritable("?. に続く書き方を SQL へ戻せません。",node);}
            return value;
        }
        // TrimEnd(' ') を除いて比べる文字。SQL の比較は、もともと後ろの空白を無視する。
        private readonly HashSet<ExpressionSyntax> comparedTexts=[];
        private bool IsReadable(ExpressionSyntax node)=>this.Part(new NativeConstantExpression(null),node) is not null;
        // 値に続けて書いた、1つのメンバーか呼び出し。
        private NativeExpression? Part(NativeExpression value,ExpressionSyntax node){
            var symbol=this.Symbol(node);
            var owner=symbol?.ContainingType;
            var kind=owner?.ToDisplayString();
            // 読めるかどうかだけを調べるときは、NULL の定数が渡る。
            var asking=value is NativeConstantExpression{Value:null};
            if(symbol is IPropertySymbol property){
                switch(property.Name){
                    case "Year" or "Month" or "Day" when kind is "System.DateTime" or "System.DateOnly":return new NativeSqlOperator(property.Name,[value]);
                    case "Hour" or "Minute" or "Second" or "DayOfYear" when kind is "System.DateTime" or "System.DateOnly":return Call("DATEPART",Keyword(property.Name.ToLowerInvariant()),value);
                    case "Date" when kind=="System.DateTime":return To("date",value);
                    case "DayNumber" when kind=="System.DateOnly":return new NativeSqlOperator("DayNumber",[value]);
                    case "Days" when kind=="System.TimeSpan":
                        return asking?value:value is NativeSqlOperator{Operator:"DateSpan",Operands:[NativeSqlConversion{Type:"date",Operand:var end},NativeSqlConversion{Type:"date",Operand:var start}]}
                            ?Call("DATEDIFF",Keyword("day"),start,end):throw Unwritable("日数の差は、(a.Date-b.Date).Days のように、日付だけにしてから引いてください。SQL は日付の境目を数えます。",node);
                    case "Length" when owner?.SpecialType==SpecialType.System_String:
                        return asking?value:value is NativeSqlOperator{Operator:"RTrim",Operands:[var text]}?new NativeSqlOperator("Len",[text])
                            :throw Unwritable("文字の長さは s.TrimEnd(' ').Length と書いてください。SQL の LEN は後ろの空白を数えません。",node);
                    default:return null;
                }
            }
            if(symbol is not IMethodSymbol{IsStatic:false,Name:var name}||node is not InvocationExpressionSyntax{ArgumentList.Arguments:var arguments}){return null;}
            if(name=="ToString"){
                // Guid.ToString() は小文字、SQL Server は大文字。
                if(arguments.Count==0&&kind=="System.Guid"){return Call("LOWER",Whole("nvarchar(36)"));}
                if(arguments is [var culture]&&IntegerName(owner!.SpecialType) is not null&&this.Symbol(culture.Expression) is IPropertySymbol{Name:"InvariantCulture"}){return Whole(owner.SpecialType==SpecialType.System_Int64?"nvarchar(20)":"nvarchar(11)");}
                return null;
            }
            if(name=="ToDateTime"&&kind=="System.DateOnly"&&arguments is [var time]&&(this.ConstantOf(time.Expression) is null&&time.Expression.IsKind(SyntaxKind.DefaultLiteralExpression)||this.Symbol(time.Expression) is IFieldSymbol{Name:"MinValue"} or IPropertySymbol{Name:"MinValue"})){return To("datetime2(7)",value);}
            if(this.IsDateAddition(node)){
                var count=arguments[0].Expression;
                if(IntegerName(this.Special(count)) is null){
                    return asking?null:throw Unwritable("日付に足す数は、整数で書いてください。SQL の DATEADD は小数を切り捨てます。",node);
                }
                return Call("DATEADD",Keyword(name[3..^1].ToLowerInvariant()),this.Expression(count),value);
            }
            if(owner?.SpecialType!=SpecialType.System_String){return null;}
            if(name is "TrimEnd" or "TrimStart" or "Trim"&&arguments is [var space]&&this.ConstantOf(space.Expression) is ' '){
                if(name!="TrimEnd"){value=new NativeSqlOperator("LTrim",[value]);}
                return name=="TrimStart"?value:new NativeSqlOperator("RTrim",[value]);
            }
            if(name=="ToUpperInvariant"&&arguments.Count==0&&(asking||value is NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"LOWER"},NativeSqlConversion{Type:"nvarchar(36)"}]})){
                return asking?value:((NativeSqlOperator)value).Operands[1];
            }
            // 大文字と小文字の対応は言語で決まるので、DB の比べ方の言語を渡した形だけを読む。
            if(name is "ToUpper" or "ToLower"&&arguments is [{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Culture"} language}]
                &&this.Symbol(language.Expression) is INamedTypeSymbol{IsStatic:true} rules&&IsTextRules(rules)){
                return Call(name[2..].ToUpperInvariant(),value);
            }
            return null;

            static NativeSqlOperator Keyword(string word)=>new("Keyword",[new NativeConstantExpression(word)]);
            // 値を全部書ける長さの文字。
            NativeSqlConversion Whole(string type){
                var text=new NativeSqlConversion(type,value);
                this.wholeTexts.Add(text);
                return text;
            }
        }
        // 数や GUID を、全部の桁を書ける長さの文字にした式。もっと長い文字の型にするなら、直に変えても同じ。
        private readonly HashSet<NativeExpression> wholeTexts=new(ReferenceEqualityComparer.Instance);
        private NativeExpression Widened(NativeExpression value,string type)=>value is NativeSqlConversion{Style:null} text&&this.wholeTexts.Contains(text)&&ReadType(type) is{Name:"varchar" or "nvarchar" or "char" or "nchar"} wanted
            &&(wanted.Length is null or -1||wanted.Length>=ReadType(text.Type)!.Length)?new NativeSqlConversion(type,text.Operand):value;

        // ---- 数の計算 ----
        private static string? ArithmeticName(BinaryExpressionSyntax value)=>value.Kind() switch{
            SyntaxKind.AddExpression=>"Add",SyntaxKind.SubtractExpression=>"Subtract",SyntaxKind.MultiplyExpression=>"Multiply",
            SyntaxKind.DivideExpression=>"Divide",SyntaxKind.ModuloExpression=>"Modulo",_=>null
        };
        private static char ArithmeticSymbol(string name)=>name switch{"Add"=>'+',"Subtract"=>'-',"Multiply"=>'*',"Divide"=>'/',_=>'%'};
        private void RequireChecked(ExpressionSyntax value){
            if(compilation.Options.CheckOverflow){return;}
            for(SyntaxNode? node=value;node is not null;node=node.Parent){
                if(node is CheckedExpressionSyntax or CheckedStatementSyntax){
                    if(node.IsKind(SyntaxKind.CheckedExpression)||node.IsKind(SyntaxKind.CheckedStatement)){return;}
                    break;
                }
            }
            throw Unwritable("整数の計算は checked(…) で囲んでください。SQL では桁あふれがエラーになり、囲まない C# とは結果が変わります。",value);
        }
        // SQL が計算の結果に付ける型。片方が整数の定数なら、もう片方の型に合わせて桁数を数える。
        private SqlTypeDescriptor? ResultOf(string operation,ExpressionSyntax left,ExpressionSyntax right){
            if(operation=="Multiply"&&this.IsOpenMultiply(left,right)){return openNumber;}
            if(this.TypeOf(left) is not{} a||this.TypeOf(right) is not{} b||!SqlTypeRules.IsNumeric(a)||!SqlTypeRules.IsNumeric(b)){return null;}
            return SqlTypeRules.Arithmetic(Literal(left,a,b),Literal(right,b,a),ArithmeticSymbol(operation));

            SqlTypeDescriptor Literal(ExpressionSyntax value,SqlTypeDescriptor type,SqlTypeDescriptor other)=>type.Name=="int"&&other.Name=="decimal"&&this.ConstantOf(this.Plain(value)) is int number
                ?SqlTypeRules.Decimal(Math.Abs((long)number).ToString(CultureInfo.InvariantCulture).Length,0):type;
        }
        // C# の a*b は小数の桁を減らさない。桁の決まりの無い数では、同じように計算する製品がある。
        private bool IsOpenMultiply(ExpressionSyntax left,ExpressionSyntax right){
            return Open(left)&&Width(this.Number(right))!=0||Open(right)&&Width(this.Number(left))!=0;

            // 引数とローカル変数の型は、掛け算を分けるためだけに見る。
            bool Open(ExpressionSyntax value)=>IsOpen(this.TypeOf(value))||this.Origin(value) switch{
                ConditionalExpressionSyntax choice=>Open(choice.WhenTrue)||Open(choice.WhenFalse),
                BinaryExpressionSyntax{RawKind:(int)SyntaxKind.CoalesceExpression} fallback=>Open(fallback.Left)||Open(fallback.Right),
                PrefixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.UnaryMinusExpression} minus=>Open(minus.Operand),
                CastExpressionSyntax cast=>Open(cast.Expression),
                IdentifierNameSyntax name=>this.Symbol(name) switch{
                    ILocalSymbol local=>this.scalarLocals.GetValueOrDefault(local) is{} held&&this.IsOpen(held),
                    IParameterSymbol parameter=>this.openParameters.Contains(parameter.Name),
                    _=>false
                },
                _=>false
            };
        }
        private static readonly SqlTypeDescriptor openNumber=SqlTypeRules.Decimal(38,19);
        private static bool IsOpen(SqlTypeDescriptor? type)=>type is{Name:"decimal",Precision:38,Scale:19};
        // 読んでいる関数の、桁の決まりの無い数の引数。
        private readonly HashSet<string> openParameters=new(StringComparer.OrdinalIgnoreCase);
        internal void DeclareOpenParameters(ImmutableArray<NativeParameter> parameters){
            this.openParameters.Clear();
            this.openParameters.UnionWith(parameters.Where(static parameter=>IsOpen(ReadType(parameter.SqlServerType))).Select(static parameter=>parameter.Name));
        }
        private bool IsOpen(NativeExpression value)=>value switch{
            NativeSqlOperator{Operator:NativeSqlOperator.OpenMultiply}=>true,
            NativeSqlConversion conversion=>IsOpen(ReadType(conversion.Type)),
            NativeParameterExpression parameter=>this.openParameters.Contains(parameter.Name),
            _=>false
        };
        // 桁の決まりの無い数を返す呼び出しの型。
        private SqlTypeDescriptor? OpenCall(InvocationExpressionSyntax call){
            if(this.Function(call,"SqlArithmetic") is{Name:"Multiply",Arguments:[var left,var right]}){return this.IsOpenMultiply(left,right)?openNumber:null;}
            return this.Symbol(call) is IMethodSymbol{ContainingType:{IsExtension:true,ExtensionParameter.Type:{} receiver}} method&&DatabaseSqlNames.ReceiverSchema(receiver) is{} schema&&DatabaseSqlNames.Of(method) is var name
                &&(this.RoutineSignature(schema,name)??ScalarSignature(method,schema,name))?.ReturnSqlType is{} type&&IsOpen(ReadType(type))?openNumber:null;
        }
        // 広げるだけの変換を外す。SQL は、計算の相手に合わせて自分で広げる。
        private ExpressionSyntax Narrow(ExpressionSyntax value){
            while(true){
                value=this.Origin(value);
                if(value is CastExpressionSyntax cast&&Width(this.Special(cast.Expression)) is >0 and var from&&Width(this.Special(cast)) is var to&&from<to&&!this.IsNullLiteral(cast.Expression)){value=cast.Expression;continue;}
                return value;
            }
        }
        private static int Width(SpecialType type)=>type switch{SpecialType.System_Byte=>1,SpecialType.System_Int16=>2,SpecialType.System_Int32=>4,SpecialType.System_Int64=>8,SpecialType.System_Decimal=>16,_=>0};
        private static string? IntegerName(SpecialType type)=>type switch{SpecialType.System_Byte=>"tinyint",SpecialType.System_Int16=>"smallint",SpecialType.System_Int32=>"int",SpecialType.System_Int64=>"bigint",_=>null};
        private NativeExpression Operand(ExpressionSyntax value)=>this.ConstantOf(value) is decimal number&&!number.ToString(CultureInfo.InvariantCulture).Contains('.')
            ?new NativeSqlOperator("DecimalLiteral",[new NativeConstantExpression(number)]):this.Expression(value);

        // fitted は、計算の結果に合わせる型。C# の計算と同じ値になる SQL を作る。
        private NativeExpression? Arithmetic(BinaryExpressionSyntax binary,SqlTypeDescriptor? fitted,string? integer=null){
            var name=ArithmeticName(binary)!;
            var type=this.Special(binary);
            if(type==SpecialType.System_String){return this.Concatenation(binary);}
            if(name=="Subtract"){
                if(this.ClrType(binary) is{} span&&UnwrapNullable(span).ToDisplayString()=="System.TimeSpan"&&this.IsDate(binary.Left)&&this.IsDate(binary.Right)){
                    return new NativeSqlOperator("DateSpan",[this.Expression(binary.Left),this.Expression(binary.Right)]);
                }
                // 年どうし、日の通し番号どうしの差。
                if(DateMember(binary.Left) is{} member&&member==DateMember(binary.Right)&&this.Expression(binary.Left) is NativeSqlOperator{Operands:[var end]} endPart&&endPart.Operator==member
                    &&this.Expression(binary.Right) is NativeSqlOperator{Operands:[var start]} startPart&&startPart.Operator==member){
                    return Call("DATEDIFF",new NativeSqlOperator("Keyword",[new NativeConstantExpression(member=="Year"?"year":"day")]),start,end);
                }
            }
            if(type is SpecialType.System_Single or SpecialType.System_Double){return this.FloatArithmetic(binary,name,type==SpecialType.System_Single?"real":"float");}
            if(type is not(SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Decimal)){return null;}
            var (left,right)=(this.Narrow(binary.Left),this.Narrow(binary.Right));
            var result=this.ResultOf(name,left,right);
            if(type!=SpecialType.System_Decimal){
                if(name is "Add" or "Subtract" or "Multiply"){this.RequireChecked(binary);}
                var wanted=integer??IntegerName(type)!;
                var a=this.Expression(left);
                // 小さい整数どうしの計算は、C# では int、SQL では小さい型のままになる。
                if(result?.Name!=wanted){a=To(wanted,a);}
                return new NativeSqlOperator(name,[a,this.Expression(right)]);
            }
            if(name=="Divide"&&fitted is null){throw Unwritable("decimal の割り算は、Math.Round(a/b,桁,MidpointRounding.ToZero) のように、残す桁を書いてください。SQL は決まった桁で切り捨てます。",binary);}
            if(result is not null&&SqlTypeRules.IsInteger(result)){
                // 整数を decimal として計算する。
                var a=To(this.TypeOf(this.Origin(binary.Left)) is{Name:"decimal"} wide?TypeText(wide):"decimal(19,0)",this.Expression(left));
                return Fit(new NativeSqlOperator(name,[a,this.Expression(right)]));
            }
            var sql=new NativeSqlOperator(name,[this.Operand(left),this.Operand(right)]);
            if(fitted is null&&name=="Multiply"&&this.IsOpenMultiply(left,right)){return sql with{Operator=NativeSqlOperator.OpenMultiply};}
            if(fitted is null&&result is not null&&this.TypeOf(left) is{} first&&this.TypeOf(right) is{} second){
                var (s1,s2)=(SqlTypeRules.Shape(first).Scale,SqlTypeRules.Shape(second).Scale);
                if(SqlTypeRules.Shape(result).Scale<(name=="Multiply"?s1+s2:Math.Max(s1,s2))){
                    throw Unwritable($"この計算は、SQL では小数 {SqlTypeRules.Shape(result).Scale} 桁に丸められます。Math.Round で残す桁を書いてください。",binary);
                }
            }
            return Fit(sql);

            NativeExpression Fit(NativeExpression value)=>fitted is null||result is not null&&SqlTypeRules.Shape(result)==SqlTypeRules.Shape(fitted)?value:To(TypeText(fitted),value);
        }
        private string? DateMember(ExpressionSyntax value)=>Segments(this.Plain(value))[^1] is var last&&last is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax
            &&this.Symbol(last) is IPropertySymbol{Name:"Year" or "DayNumber"} property&&property.ContainingType.ToDisplayString() is "System.DateTime" or "System.DateOnly"?property.Name:null;
        private NativeSqlOperator FloatArithmetic(BinaryExpressionSyntax binary,string name,string type){
            var (left,right)=(this.Origin(binary.Left),this.Origin(binary.Right));
            if(name=="Modulo"||name=="Divide"&&(this.ConstantOf(right) is not{} divisor||Convert.ToDouble(divisor,CultureInfo.InvariantCulture)==0)){
                throw Unwritable("float の割り算は、割る数が 0 でない定数のときだけ SQL へ戻せます。0 で割ると、SQL はエラー、C# は無限大になります。",binary);
            }
            // 片方が float なら、もう片方は SQL が自分で float にする。
            if(this.TypeOf(right)?.Name==type){left=Exact(left);}
            else if(this.TypeOf(left)?.Name==type){right=Exact(right);}
            var a=Item(left);
            if(this.TypeOf(left)?.Name!=type&&this.TypeOf(right)?.Name!=type){a=To(type,a);}
            return new(name,[a,Item(right)]);

            ExpressionSyntax Exact(ExpressionSyntax value)=>value is CastExpressionSyntax cast&&Width(this.Number(cast.Expression))!=0&&!this.IsNullLiteral(cast.Expression)?this.Origin(cast.Expression):value;
            NativeExpression Item(ExpressionSyntax value)=>this.ConstantOf(value) switch{
                float number when number==MathF.Truncate(number)&&MathF.Abs(number)<=1000000&&!ReferenceEquals(value,left)|this.ConstantOf(right) is null=>new NativeConstantExpression((int)number),
                double number when number==Math.Truncate(number)&&Math.Abs(number)<=1000000&&!ReferenceEquals(value,left)|this.ConstantOf(right) is null=>new NativeConstantExpression((int)number),
                _=>this.Expression(value)
            };
        }
        // C# の文字の + は、NULL を空の文字として扱う。
        private NativeExpression? Concatenation(BinaryExpressionSyntax binary){
            if(!binary.IsKind(SyntaxKind.AddExpression)||!this.IsText(binary.Left)||!this.IsText(binary.Right)){return null;}
            var parts=new List<ExpressionSyntax>();
            Collect(binary);
            if(parts.Any(this.MayBeNull)){return new NativeSqlOperator("ConcatStrings",[..parts.Select(this.Expression)]);}
            return parts.Select(this.Expression).Aggregate(static(left,right)=>new NativeSqlOperator("Concat",[left,right]));

            void Collect(ExpressionSyntax value){
                if(this.Plain(value) is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.AddExpression} inner&&this.IsText(inner)){Collect(inner.Left);Collect(inner.Right);}else{parts.Add(value);}
            }
        }

        // Math.Round(値,桁,向き)
        private (ExpressionSyntax Value,int Digits,bool Truncates)? RoundCall(ExpressionSyntax expression){
            if(this.Plain(expression) is not InvocationExpressionSyntax{ArgumentList.Arguments:var arguments} call||this.Symbol(call) is not IMethodSymbol{IsStatic:true,Name:"Round" or "Truncate"} method
                ||method.ContainingType.ToDisplayString()!="System.Math"){return null;}
            if(method.Parameters[0].Type.SpecialType!=SpecialType.System_Decimal){throw Unwritable("Math.Round は decimal の値だけを SQL に戻せます。",call);}
            if(method.Name=="Truncate"){return(arguments[0].Expression,0,true);}
            var mode=arguments.Count>1&&this.Symbol(arguments[^1].Expression) is IFieldSymbol{ContainingType.Name:"MidpointRounding"} field?field.Name:null;
            var digits=arguments.Count==3||mode is null&&arguments.Count==2?this.ConstantOf(arguments[1].Expression) as int?:0;
            return mode is "ToZero" or "AwayFromZero"&&digits is{} count?(arguments[0].Expression,count,mode=="ToZero")
                :throw Unwritable("Math.Round には、桁を定数で、丸め方を MidpointRounding.AwayFromZero か ToZero で書いてください。書かないと、.5 を偶数の側へ丸めるので SQL と結果が変わります。",call);
        }
        private NativeExpression Round(ExpressionSyntax value,int digits,bool truncates){
            var inner=this.Origin(value);
            if(inner is BinaryExpressionSyntax binary&&ArithmeticName(binary) is{} name&&this.Special(binary)==SpecialType.System_Decimal){
                var natural=this.ResultOf(name,this.Narrow(binary.Left),this.Narrow(binary.Right));
                if(natural is not null&&SqlTypeRules.IsInteger(natural)){natural=null;}
                // SQL が自分で切り捨てる桁と同じなら、割り算だけでよい。money の掛け算は四捨五入になる。
                var own=natural is not null&&Math.Min(SqlTypeRules.Shape(natural).Scale,28)==digits&&(name=="Divide"?truncates:natural.Name=="money"&&!truncates);
                if(name=="Divide"){
                    var divided=this.Arithmetic(binary,natural??SqlTypeRules.Decimal(38,digits))!;
                    if(natural is null&&divided is NativeSqlConversion conversion){divided=conversion.Operand;}
                    if(own){return divided;}
                    if(natural is not null&&SqlTypeRules.Shape(natural).Scale<digits){throw Unwritable($"この割り算は、SQL では小数 {SqlTypeRules.Shape(natural).Scale} 桁までしか残りません。",value);}
                    return Rounded(divided);
                }
                if(own){return this.Arithmetic(binary,natural)!;}
            }
            return Rounded(this.Expression(value));

            NativeExpression Rounded(NativeExpression operand)=>new NativeSqlOperator("Round",truncates
                ?[operand,new NativeConstantExpression(digits),new NativeConstantExpression(1)]:[operand,new NativeConstantExpression(digits)]);
        }

        // 数の型を変える (型)値。ほかの変換は null を返す。
        private NativeExpression? PlainCast(CastExpressionSyntax cast){
            if(this.IsNullLiteral(cast.Expression)){return null;}
            var (from,to)=(this.Number(cast.Expression),this.Special(cast));
            if(from==to&&Width(to)!=0){return this.Expression(cast.Expression);}
            if(this.Function(cast.Expression,"ConversionFunctions") is not null){return null;}
            if(this.Plain(cast.Expression) is InvocationExpressionSyntax call&&this.IntegerAverage(call,to) is{} average){return average;}
            if(IntegerName(to) is not{} target){return null;}
            var inner=this.Origin(cast.Expression);
            if(Width(from) is 4 or 8&&Width(to) is 1 or 2&&inner is BinaryExpressionSyntax binary&&ArithmeticName(binary) is{} name
                &&this.ResultOf(name,this.Narrow(binary.Left),this.Narrow(binary.Right))?.Name==target){return this.Arithmetic(binary,null,target);}
            // 小さい整数の符号を変えても、SQL では同じ型のまま。
            if(Width(from)==4&&to==SpecialType.System_Int16&&inner is PrefixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.UnaryMinusExpression,Operand:var negated}&&Width(this.Special(negated)) is 1 or 2){
                this.RequireChecked(cast);
                return new NativeUnaryExpression("-",this.Expression(negated));
            }
            if(from is SpecialType.System_Double or SpecialType.System_Single){
                this.RequireChecked(cast);
                return To(target,this.Expression(cast.Expression));
            }
            if(Width(from)!=0&&from!=SpecialType.System_Decimal){
                if(Width(from)>Width(to)){this.RequireChecked(cast);}
                return To(target,this.Expression(cast.Expression));
            }
            if(from!=SpecialType.System_Decimal){return null;}
            // money を整数にすると、SQL は四捨五入し、decimal なら切り捨てる。C# は、いつも切り捨てる。
            if(this.RoundCall(inner) is{Digits:0} round){
                var type=this.TypeOf(round.Value);
                if(!round.Truncates&&type?.Name is "money" or "smallmoney"||round.Truncates&&type?.Name=="decimal"){return To(target,this.Expression(round.Value));}
                return To(target,this.Expression(inner));
            }
            return To(target,this.TypeOf(inner)?.Name=="decimal"||inner is BinaryExpressionSyntax&&this.TypeOf(inner)?.Name is not("money" or "smallmoney")
                ?this.Expression(cast.Expression):this.Round(cast.Expression,0,true));
        }

        // ---- 集約 ----
        // Enumerable.Count(行)、Count(行,条件)、Max(値の並び) など。行は GROUP BY の組か、問い合わせ。
        private (ExpressionSyntax Rows,LambdaExpressionSyntax? Value,bool Distinct) Values(ExpressionSyntax source){
            source=this.Plain(source);
            var distinct=false;
            if(this.EnumerableCall(source) is{Name:"Distinct",Arguments:[var all]}){(source,distinct)=(this.Plain(all),true);}
            return this.EnumerableCall(source) is{Name:"Select",Arguments:[var rows,LambdaExpressionSyntax value]}&&Parameters(value).Length==1?(rows,value,distinct):(source,null,distinct);
        }
        private (string Name,ExpressionSyntax[] Arguments)? EnumerableCall(ExpressionSyntax value)=>
            this.Plain(value) is InvocationExpressionSyntax call&&this.Symbol(call) is IMethodSymbol{IsStatic:true,ReducedFrom:null} method&&method.ContainingType.ToDisplayString()==EnumerableType
                ?(method.Name,[..call.ArgumentList.Arguments.Select(static argument=>argument.Expression)]):null;
        private NativeExpression? LinqAggregate(InvocationExpressionSyntax call){
            if(this.EnumerableCall(call) is not var (name,arguments)||name is not("Count" or "LongCount" or "Min" or "Max" or "Sum")){return null;}
            var (rows,value,distinct)=this.Values(arguments[0]);
            var second=arguments.ElementAtOrDefault(1) as LambdaExpressionSyntax;
            if(arguments.Length>2||arguments.Length==2&&(second is null||Parameters(second).Length!=1)){return null;}
            if(name is "Count" or "LongCount"){
                var function=name=="LongCount"?"COUNT_BIG":"COUNT";
                if(!distinct){
                    // 数えるだけなら、値は要らない。
                    if(second is null){return this.Aggregated(rows,()=>new NativeGroupedAggregate(function,null,false));}
                    if(value?.ExpressionBody is{} chosen&&this.TestedForNull(second.ExpressionBody!) is{Exists:true} kept&&this.Symbol(this.Plain(kept.Value)) is IParameterSymbol){
                        return this.Aggregated(rows,()=>this.WithRow(value,()=>new NativeGroupedAggregate(function,this.AggregateOperand(chosen),false)));
                    }
                    // 選んだ列の組に条件を付けるときは、選んだ結果を1つの表とみなして数える。
                    if(value is not null){rows=arguments[0];}
                    return this.Aggregated(rows,()=>this.WithRow(second,()=>new NativeGroupedAggregate(function,this.TestedForNull(second.ExpressionBody!) is{Exists:true} tested
                        ?this.AggregateOperand(tested.Value):new NativeSqlOperator("Case",[this.Condition(second.ExpressionBody!),new NativeConstantExpression(1),new NativeConstantExpression(null)]),false)));
                }
                if(value?.ExpressionBody is not{} item){return null;}
                if(second is null?this.WithRow(value,()=>this.MayBeNull(item)):this.TestedForNull(second.ExpressionBody!) is not{Exists:true}){
                    throw Unwritable("重複を除いて数えるときは、NULL を除く条件 v=>v!=null を書いてください。SQL の COUNT(DISTINCT) は NULL を数えません。",call);
                }
                return this.Aggregated(rows,()=>this.WithRow(value,()=>new NativeGroupedAggregate(function,this.AggregateOperand(item),true)));
            }
            var selector=value??second;
            if(selector?.ExpressionBody is not{} operand||value is not null&&second is not null){return null;}
            if(this.IsText(operand)){throw Unwritable("文字の最小・最大は、比べ方を渡す関数で書いてください。渡さないと、実行する PC の設定で結果が変わります。",call);}
            // まとめた行を読むかは、まとめた行の中へ移る前に決める。
            var grouped=this.IsGroup(rows)&&!this.readsEmptyFrame;
            return this.Aggregated(rows,()=>this.WithRow(selector,()=>{
                var aggregate=new NativeGroupedAggregate(name.ToUpperInvariant(),this.AggregateOperand(operand),distinct);
                // .NET の Sum は、足す値が無いと 0 になる。SQL の SUM は NULL になる。
                return name!="Sum"||grouped&&!this.MayBeNull(operand)?(NativeExpression)aggregate:new NativeSqlOperator("Coalesce",[aggregate,new NativeConstantExpression(0)]);
            }));
        }
        // SQL の集約は、型の分からない NULL を受け取れない。重複を除いて数える文字は、比べ方で同じ物をまとめるキーにしてある。
        private NativeExpression AggregateOperand(ExpressionSyntax value)=>this.GroupKey(value) is var operand&&operand is NativeConstantExpression{Value:null}&&this.ClrType(value) is{} type
            ?To(this.DefaultType(UnwrapNullable(type))??(TypeName(UnwrapNullable(type))=="System.DateTime"?"datetime2(7)":"decimal(28,0)"),operand):operand;
        private NativeExpression Aggregated(ExpressionSyntax rows,Func<NativeExpression> read)=>this.IsGroup(rows)?read():this.Aggregated(rows,this.InSubquery(read));
        // (int?)Enumerable.Average(整数の並び)。SQL の整数の平均は、小数を切り捨てた整数になる。
        private NativeExpression? IntegerAverage(InvocationExpressionSyntax call,SpecialType target){
            if(this.EnumerableCall(call) is not{Name:"Average",Arguments:[var source]}||this.Values(source) is not{Value:{ExpressionBody:{} item} value,Rows:var rows,Distinct:var distinct}
                ||this.Special(item)!=target||target is not(SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Decimal)){return null;}
            return this.Aggregated(rows,()=>this.WithRow(value,()=>{
                var operand=this.AggregateOperand(item);
                return new NativeGroupedAggregate("AVG",operand,distinct);
            }));
        }

        // Math.Round(Enumerable.Average(小数の並び),桁,向き)。SQL の AVG は、決まった桁で切り捨てた値になる。
        private NativeExpression? RoundedAverage(ExpressionSyntax expression,(ExpressionSyntax Value,int Digits,bool Truncates) round){
            if(this.DecimalAverage(round.Value) is not var (call,scale)){return null;}
            if(round.Digits>scale||round.Digits==scale&&!round.Truncates){
                throw Unwritable(FormattableString.Invariant($"この平均は、Math.Round(平均,{scale},MidpointRounding.ToZero) と書いてください。SQL の AVG は小数{scale}桁で切り捨てます。"),expression);
            }
            var average=this.IntegerAverage(call,SpecialType.System_Decimal);
            return average is null||round.Digits==scale?average
                :new NativeSqlOperator("Round",[average,new NativeConstantExpression(round.Digits),..round.Truncates?new NativeExpression[]{new NativeConstantExpression(1)}:[]]);
        }
        private (InvocationExpressionSyntax Call,int Scale)? DecimalAverage(ExpressionSyntax value){
            value=this.Origin(value);
            if(value is not InvocationExpressionSyntax call||this.Special(call)!=SpecialType.System_Decimal||this.EnumerableCall(call) is not{Name:"Average",Arguments:[var source]}
                ||this.Values(source) is not{Value.ExpressionBody:{} item}){return null;}
            return this.TypeOf(item) switch{
                {Name:"money" or "smallmoney"}=>(call,4),{Name:"decimal"} type=>(call,Math.Max((int)(type.Scale??0),6)),
                _=>throw Unwritable("平均する値の小数の桁が決まらないので、SQL の AVG と同じ桁に合わせられません。列の値を直に平均してください。",call)
            };
        }

        // LIKE に書く照合順序。列がもともとその照合順序で、相手が定数か変数なら、SQL には書かなくてよい。
        private NativeConstantExpression LikeCollation(ExpressionSyntax value,ExpressionSyntax pattern,string collation){
            var last=Segments(this.Origin(value))[^1];
            if(last is InvocationExpressionSyntax){last=StrictText(last) is{} text?Segments(this.Origin(text))[^1]:last;}
            var natural=last is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax&&this.Symbol(last) is IPropertySymbol column&&SqlColumnDeclarations.Read(column,compilation)?.Collation==collation
                &&(this.ConstantOf(pattern) is string||this.Origin(pattern) is IdentifierNameSyntax);
            return new(natural?null:collation);
        }

        // ---- 現在の日時 ----
        private (string Function,string Type)? ClockName(ExpressionSyntax value)=>this.Plain(value) is MemberAccessExpressionSyntax access
            &&this.Symbol(access) is IPropertySymbol{IsStatic:true,Name:"Now" or "UtcNow"} clock?(clock.ContainingType.ToDisplayString(),clock.Name) switch{
                ("System.DateTime","Now")=>("SYSDATETIME","datetime2(7)"),
                ("System.DateTime","UtcNow")=>("SYSUTCDATETIME","datetime2(7)"),
                ("System.DateTimeOffset","Now")=>("SYSDATETIMEOFFSET","datetimeoffset(7)"),
                _=>null
            }:null;
        // DateTime.Now は細かい桁まであるので、SYSDATETIME() に当たる。datetime へ入れるときだけ、短い GETDATE() にする。
        // どこでも GETDATE() にすると、約3ミリ秒に丸まり、細かい時刻と比べたときに前後が逆になりうる。
        private static NativeExpression CoarseClock(NativeExpression value)=>value is NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:string name}]}?name switch{
            "SYSDATETIME"=>Call("GETDATE"),"SYSUTCDATETIME"=>Call("GETUTCDATE"),_=>value
        }:value;
        /// <summary>現在の日時を先に1度だけ読んで、次の1つの文の中で使う変数か。SQL では、1つの文の中の現在の日時はどこでも同じなので、変数は要らない。</summary>
        private bool IsStatementClock(VariableDeclaratorSyntax variable,ILocalSymbol local){
            if(variable.Initializer?.Value is not{} value||this.ClockName(value) is null||variable.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>() is not{Parent:BlockSyntax block} declaration){return false;}
            var users=block.DescendantNodes().OfType<IdentifierNameSyntax>().Where(name=>name.Identifier.ValueText==local.Name&&SymbolEqualityComparer.Default.Equals(this.Symbol(name),local))
                .Select(name=>{
                    // ラムダ式の中の文は、それを渡した文の一部とみなす。
                    var path=name.Ancestors().TakeWhile(node=>node!=block).ToList();
                    var lambda=path.FindLastIndex(static node=>node is LambdaExpressionSyntax);
                    return (Statement:path.Skip(lambda+1).OfType<StatementSyntax>().First(),Repeated:path.Any(static node=>node is WhileStatementSyntax or ForStatementSyntax or DoStatementSyntax or ForEachStatementSyntax),
                        Assigned:name.Parent is AssignmentExpressionSyntax assignment&&assignment.Left==name);
                }).ToList();
            return users.Count!=0&&users.TrueForAll(user=>!user.Repeated&&!user.Assigned&&user.Statement==users[0].Statement)
                &&block.Statements.IndexOf(users[0].Statement) is >=0 and var used&&block.Statements.Skip(block.Statements.IndexOf(declaration)+1).Take(used-block.Statements.IndexOf(declaration)-1)
                    .All(statement=>statement is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{Left:var position}}&&this.IsWindowMember(position,"Line")
                        ||statement is LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:{} other}]}&&this.ClockName(other) is not null);
        }

        // ---- 日付の定数 ----
        private NativeSqlConversion? DateConstant(ExpressionSyntax expression,SqlTypeDescriptor? type,bool compared=false){
            if(expression is not BaseObjectCreationExpressionSyntax{Initializer:null,ArgumentList.Arguments:{Count:2 or 3 or 4 or 6 or 7} arguments}||this.ClrType(expression) is not{} created){return null;}
            if(created.ToDisplayString()=="System.TimeOnly"){return this.TimeConstant(expression,arguments);}
            if(arguments.Count is 2 or 4||created.ToDisplayString() is not("System.DateTime" or "System.DateOnly")){return null;}
            var parts=arguments.Select(argument=>this.ConstantOf(argument.Expression)).ToArray();
            if(parts.Any(static part=>part is not int)){return null;}
            var numbers=parts.Cast<int>().ToArray();
            DateTime value;
            try{value=new(numbers[0],numbers[1],numbers[2],numbers.ElementAtOrDefault(3),numbers.ElementAtOrDefault(4),numbers.ElementAtOrDefault(5),numbers.ElementAtOrDefault(6));}
            catch(ArgumentOutOfRangeException){throw Unwritable("この日付はありません。",expression);}
            // datetime は 1/300 秒刻みなので、ミリ秒のある値はずれる(DATEDIFF などで差が出る)。列との比較のほかでは datetime2 にする。
            var fits=value.Year>=1753&&(value.Millisecond==0||compared&&value.Millisecond%10 is 0 or 3 or 7);
            var name=created.Name=="DateOnly"&&type is null?"date":type is null||type.Name=="date"&&value.TimeOfDay!=TimeSpan.Zero?fits?"datetime":"datetime2(3)":TypeText(type);
            if(name=="datetime"&&value.Year<1753||name=="smalldatetime"&&value.Year is <1900 or >2078){name="datetime2(3)";}
            return value.TimeOfDay==TimeSpan.Zero?new(name,new NativeConstantExpression(value.ToString("yyyyMMdd",CultureInfo.InvariantCulture)),112)
                :new(name,new NativeConstantExpression(value.ToString(value.Millisecond==0?"yyyy-MM-ddTHH:mm:ss":"yyyy-MM-ddTHH:mm:ss.fff",CultureInfo.InvariantCulture)),126);
        }
        private NativeSqlConversion? TimeConstant(ExpressionSyntax expression,SeparatedSyntaxList<ArgumentSyntax> arguments){
            var parts=arguments.Select(argument=>this.ConstantOf(argument.Expression)).ToArray();
            if(parts.Length>4||parts.Any(static part=>part is not int)){return null;}
            var numbers=parts.Cast<int>().ToArray();
            TimeOnly value;
            try{value=new(numbers[0],numbers[1],numbers.ElementAtOrDefault(2),numbers.ElementAtOrDefault(3));}
            catch(ArgumentOutOfRangeException){throw Unwritable("この時刻はありません。",expression);}
            return new("time(7)",new NativeConstantExpression(value.ToString(value.Millisecond==0?"HH:mm:ss":"HH:mm:ss.fff",CultureInfo.InvariantCulture)));
        }

        // ---- SQL の型 ----
        private static string TypeText(SqlTypeDescriptor type)=>type.Name switch{
            "decimal"=>FormattableString.Invariant($"decimal({type.Precision??18},{type.Scale??0})"),
            "datetime2"=>FormattableString.Invariant($"datetime2({type.Scale??7})"),
            "varchar" or "nvarchar" or "char" or "nchar" or "varbinary" or "binary"=>Sized(type.Name,type.Length??-1),
            _=>type.Name
        };
        private static SqlTypeDescriptor? ReadType(string? text){
            if(text is null){return null;}
            var open=text.IndexOf('(',StringComparison.Ordinal);
            if(open<0){return new(text=="numeric"?"decimal":text);}
            var name=text[..open]=="numeric"?"decimal":text[..open];
            var sizes=text[(open+1)..^1].Split(',').Select(static part=>part.Trim()=="max"?-1:int.Parse(part,CultureInfo.InvariantCulture)).ToArray();
            return name switch{
                "decimal"=>SqlTypeRules.Decimal(sizes[0],sizes.ElementAtOrDefault(1)),
                "datetime2" or "time" or "datetimeoffset"=>new(name,null,null,(byte)sizes[0]),
                _=>new(name,sizes[0])
            };
        }
        // 数の型。decimal へ自動で変わる money と decimal(桁,小数) の型は、decimal とみなす。
        private SpecialType Number(ExpressionSyntax value)=>this.ClrType(value) is not{} type?SpecialType.None
            :MoneyStorage(type) is not null||SqlServer.Types.FixedDecimal.IsType(UnwrapNullable(type))?SpecialType.System_Decimal:UnwrapNullable(type).SpecialType;
        /// <summary>SQL に書いたときの値の型。C# だけからは分からないときは null。</summary>
        private SqlTypeDescriptor? TypeOf(ExpressionSyntax value){
            value=this.Origin(value);
            switch(this.ConstantOf(value)){
                case int or byte or short:return SqlTypeRules.Int;
                case long number:return number is >=int.MinValue and <=int.MaxValue?SqlTypeRules.Int:SqlTypeRules.BigInt;
                case decimal number:{
                    var text=Math.Abs(number).ToString(CultureInfo.InvariantCulture);
                    var scale=text.Contains('.')?text.Length-text.IndexOf('.',StringComparison.Ordinal)-1:0;
                    return SqlTypeRules.Decimal(Math.Max(Math.Max(1,text.Replace(".","",StringComparison.Ordinal).TrimStart('0').Length),scale),scale);
                }
                case string text:return SqlTypeRules.NVarChar(Math.Max(1,text.Length),null);
            }
            switch(value){
                case IdentifierNameSyntax:
                    var name=this.Symbol(value) switch{
                        ILocalSymbol local when this.scalarLocals.GetValueOrDefault(local) is NativeParameterExpression variable=>variable.Name,
                        IParameterSymbol parameter=>parameter.Name,_=>null
                    };
                    if(name is not null&&this.variableTypes.TryGetValue(name,out var declared)){return ReadType(declared);}
                    break;
                case MemberAccessExpressionSyntax or MemberBindingExpressionSyntax when this.Symbol(value) is{} symbol&&this.ColumnType(symbol) is{} column:return column;
                case ConditionalAccessExpressionSyntax access:return this.TypeOf(access.WhenNotNull);
                case ConditionalExpressionSyntax choice:return this.Shared(choice.WhenTrue,choice.WhenFalse);
                case BinaryExpressionSyntax{RawKind:(int)SyntaxKind.CoalesceExpression} fallback:return this.Shared(fallback.Left,fallback.Right);
                case BinaryExpressionSyntax binary when ArithmeticName(binary) is{} operation&&this.Special(binary)!=SpecialType.System_String:
                    var result=this.ResultOf(operation,this.Narrow(binary.Left),this.Narrow(binary.Right));
                    var clr=IntegerName(this.Special(binary));
                    return clr is not null?new(clr):result is not null&&SqlTypeRules.IsInteger(result)?null:result;
                case PrefixUnaryExpressionSyntax{RawKind:(int)SyntaxKind.UnaryMinusExpression} minus:return this.TypeOf(minus.Operand);
                case CastExpressionSyntax cast when !this.IsNullLiteral(cast.Expression):
                    if(this.Special(cast)==SpecialType.System_Decimal){
                        return this.Special(cast.Expression) switch{
                            SpecialType.System_Byte=>SqlTypeRules.Decimal(3,0),SpecialType.System_Int16=>SqlTypeRules.Decimal(5,0),SpecialType.System_Int32=>SqlTypeRules.Decimal(10,0),
                            SpecialType.System_Int64=>SqlTypeRules.Decimal(19,0),SpecialType.System_Double or SpecialType.System_Single=>null,_=>this.TypeOf(cast.Expression)
                        };
                    }
                    // ? が付くだけの変換では、型は変わらない。
                    if(this.ClrType(cast) is{} to&&this.ClrType(cast.Expression) is{} from&&SymbolEqualityComparer.Default.Equals(UnwrapNullable(to),UnwrapNullable(from))){return this.TypeOf(cast.Expression);}
                    break;
                // 番号を付けた行の、前後の行の値と集計。値を選ぶ式か、集計の式の型になる。
                case InvocationExpressionSyntax{ArgumentList.Arguments:var given} read when this.Symbol(read) is IMethodSymbol known&&IsWindowRow(known.ContainingType)
                    &&given.Select(static argument=>argument.Expression).OfType<LambdaExpressionSyntax>().FirstOrDefault() is{ExpressionBody:{} chosen}:return this.TypeOf(chosen);
                case InvocationExpressionSyntax call:
                    if(this.RoundCall(call) is{} round){return this.TypeOf(round.Value);}
                    if(this.DecimalAverage(call) is var (_,digits0)){return digits0==4?new("money"):SqlTypeRules.Decimal(38,digits0);}
                    if(this.ValueCall(call) is var (function,argument)){
                        return function.Length==0?SqlTypeRules.Date:this.TypeOf(argument) is not{} type0?null:function!="ABS"&&type0.Name=="decimal"?SqlTypeRules.Decimal(type0.Precision??18,0):type0;
                    }
                    if(this.IsDateAddition(call)){return (Receiver(call)??call.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression) is{} date?this.TypeOf(date):null;}
                    if(this.Symbol(call) is IMethodSymbol method&&IsVariableFunction(method)){return ReadType(this.VariableType(call,method));}
                    if(this.Function(call,"SqlArithmetic") is{Name:"Fit",Arguments:[_,var precision,var digits]}&&this.ConstantOf(precision) is int p&&this.ConstantOf(digits) is int s){return SqlTypeRules.Decimal(p,s);}
                    if(this.Function(call,"ConversionFunctions") is{Name:"ToMoney",Arguments:[_,var small]}){return new(this.ConstantOf(small) is true?"smallmoney":"money");}
                    if(this.OpenCall(call) is{} open){return open;}
                    break;
            }
            // C# の型だけで決まるもの。decimal と日付は、いくつかの型があるので決められない。
            return this.ClrType(value) is{} type&&this.DefaultType(UnwrapNullable(type)) is{} standard?ReadType(standard):null;
        }
        private SqlTypeDescriptor? Shared(ExpressionSyntax left,ExpressionSyntax right)=>this.IsNullLiteral(left)?this.TypeOf(right):this.IsNullLiteral(right)?this.TypeOf(left)
            :this.TypeOf(left) is{} a&&this.TypeOf(right) is{} b?SqlTypeRules.Common(a,b):null;
        private SqlTypeDescriptor? ColumnType(ISymbol symbol){
            if((symbol switch{IPropertySymbol property=>property.Type,IFieldSymbol field=>field.Type,_=>null}) is not{} type){return null;}
            var clr=UnwrapNullable(type);
            if(SqlServer.Types.FixedDecimal.ReadFormat(clr,compilation) is{} format){return SqlTypeRules.Decimal(format.Precision,format.Scale);}
            if(MoneyStorage(clr) is{} money){return new(money);}
            var declared=SqlColumnDeclarations.Read(symbol,compilation);
            // 表の decimal の列は、型を書かなければ money。
            if(declared?.SqlTypeName is not{} name){
                return clr.SpecialType==SpecialType.System_Decimal&&symbol is IPropertySymbol{ContainingType:{TypeKind:TypeKind.Struct,IsRecord:false,IsTupleType:false}} stored
                    &&(stored.IsPartialDefinition||stored.PartialDefinitionPart is not null)?new("money"):null;
            }
            return name switch{
                "decimal" or "numeric"=>declared.Precision>0?SqlTypeRules.Decimal(declared.Precision,Math.Max(0,declared.Scale)):null,
                "datetime2" or "time" or "datetimeoffset"=>new(name,null,null,declared.Scale>=0?(byte)declared.Scale:null),
                _=>new(name,declared.MaximumLength>=0?declared.MaximumLength:null,null,null,declared.Collation)
            };
        }
    }
}
