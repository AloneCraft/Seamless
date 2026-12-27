using System.Globalization;
using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;
using Seamless.Database.Oracle.Syntax;

namespace Seamless.Database.Oracle;

internal enum OracleLiteralKind{Null,True,False,Number,Double,Text,Date,Timestamp}

// 読み取った式。
internal abstract record OracleExpression;
internal sealed record OracleLiteral(OracleLiteralKind Kind,string Text="") :OracleExpression;
/// <summary>名前。囲まない名前は、大文字にしてある。</summary>
/// <param name="Optional">後ろに (+) が付いているか。</param>
internal sealed record OracleName(string[] Parts,bool Optional=false):OracleExpression{
    public override string ToString()=>string.Join(".",this.Parts);
}
internal sealed record OracleNot(OracleExpression Operand):OracleExpression;
internal sealed record OracleMinus(OracleExpression Operand):OracleExpression;
/// <summary>AND、OR、比較、四則、|| のどれか。</summary>
internal sealed record OracleBinary(string Operator,OracleExpression Left,OracleExpression Right):OracleExpression;
internal sealed record OracleIsNull(OracleExpression Operand,bool Not):OracleExpression;
internal sealed record OracleBetween(OracleExpression Operand,OracleExpression Low,OracleExpression High,bool Not):OracleExpression;
internal sealed record OracleInList(OracleExpression Operand,OracleExpression[] Items,bool Not):OracleExpression;
internal sealed record OracleInQuery(OracleExpression Operand,OracleQuery Query,bool Not):OracleExpression;
internal sealed record OracleLike(OracleExpression Operand,OracleExpression Pattern,OracleExpression? Escape,bool Not):OracleExpression;
internal sealed record OracleExists(OracleQuery Query):OracleExpression;
internal sealed record OracleScalarQuery(OracleQuery Query):OracleExpression;
internal sealed record OracleCase(OracleExpression? Input,(OracleExpression When,OracleExpression Then)[] Branches,OracleExpression? Else):OracleExpression;
internal sealed record OracleCast(OracleExpression Operand,string Type,int? First,int? Second,bool CountsBytes):OracleExpression;
/// <summary>INTERVAL '数' 単位。</summary>
internal sealed record OracleInterval(string Text,string Unit):OracleExpression;
internal sealed record OracleCall(string Name,OracleExpression[] Arguments,bool Distinct=false,bool Star=false):OracleExpression{
    internal OracleWindow? Over{get;init;}
}
/// <summary>OVER の中身。</summary>
internal sealed record OracleWindow(OracleExpression[] Partition,OracleOrder[] Order,OracleFrame? Frame);
/// <summary>集計する行の範囲。負の数は前の行、正の数は後の行、null は端まで。</summary>
internal sealed record OracleFrame(bool Rows,int? First,int? Last);

// 読み取った問い合わせ。
internal sealed record OracleCommonTable(string Name,string[] Columns,OracleQuery Query);
/// <param name="NullsFirst">NULL を先に並べるか。書いていなければ null。</param>
internal sealed record OracleOrder(OracleExpression Value,bool Descending,bool? NullsFirst);
internal abstract record OracleQuery{
    internal OracleCommonTable[] Tables{get;init;}=[];
    /// <summary>並べ替えがあるか。</summary>
    internal bool Ordered{get;init;}
    /// <summary>並べ替え。手続きの中の問い合わせでだけ読む。</summary>
    internal Lazy<OracleOrder[]>? Order{get;init;}
}
/// <param name="Expression">null なら * か、表の名前.*。</param>
internal sealed record OracleItem(OracleExpression? Expression,string? Name,string? Qualifier=null);
internal sealed record OracleSelect(bool Distinct,OracleItem[] Items,OracleSource[] From,OracleExpression? Where,OracleExpression[] GroupBy,OracleExpression? Having):OracleQuery;
/// <summary>UNION、INTERSECT、EXCEPT のどれか。MINUS は EXCEPT にしてある。</summary>
internal sealed record OracleSetQuery(string Operator,bool All,OracleQuery Left,OracleQuery Right):OracleQuery;
internal abstract record OracleSource;
internal sealed record OracleTableSource(string? Schema,string Name,string Alias):OracleSource;
internal sealed record OracleDerivedSource(OracleQuery Query,string Alias):OracleSource;
/// <param name="Kind">INNER、LEFT、RIGHT、FULL、CROSS のどれか。</param>
internal sealed record OracleJoin(string Kind,OracleSource Left,OracleSource Right,OracleExpression? On,string[] Using):OracleSource;

/// <summary>
/// Oracle の SQL を、構文の木から、意味だけの形へ直す。
/// 読み飛ばす部分を作らない。直し方の無い部分が1つでもあれば、理由を付けて <see cref="NotSupportedException"/> にする。
/// </summary>
internal static partial class OracleSyntaxTree{
    private static NotSupportedException Refuse(string reason)=>new(reason);
    private static NotSupportedException Refuse(string reason,ParserRuleContext context)=>new(reason+" 書かれた形: "+Written(context));
    /// <summary>元の文のとおりの文字。長ければ途中までにする。</summary>
    private static string Written(ParserRuleContext context){
        var text=context.Start.InputStream.GetText(new(context.Start.StartIndex,Math.Max(context.Start.StartIndex,context.Stop?.StopIndex??context.Start.StopIndex))).ReplaceLineEndings(" ");
        return text.Length>80?text[..80]+"…":text;
    }

    // ---- 入口 ----
    /// <summary>ビューの問い合わせを読む。</summary>
    internal static OracleQuery View(string text)=>Read(text,static parser=>parser.subquery(),static (parser,query)=>{
        // WITH READ ONLY と WITH CHECK OPTION は、ビューへの書き込みの決まり。読む行は変わらない。
        if(parser.CurrentToken.Type==PlSqlParser.WITH){parser.subquery_restriction_clause();}
        return query;
    },Query);

    /// <summary>検査の制約の条件を読む。</summary>
    internal static OracleExpression Condition(string text)=>Read(text,static parser=>parser.condition(),static (_,condition)=>condition,Condition);

    private sealed class Listener:IAntlrErrorListener<int>,IAntlrErrorListener<IToken>{
        public void SyntaxError(TextWriter output,IRecognizer recognizer,int symbol,int line,int column,string message,RecognitionException error)=>throw Bad(line,column);
        public void SyntaxError(TextWriter output,IRecognizer recognizer,IToken symbol,int line,int column,string message,RecognitionException error)=>throw Bad(line,column);
        private static NotSupportedException Bad(int line,int column)=>Refuse(string.Create(CultureInfo.InvariantCulture,$"SQL を読めません({line}行 {column+1}文字目)。"));
    }
    private static TResult Read<TContext,TResult>(string text,Func<PlSqlParser,TContext> rule,Func<PlSqlParser,TContext,TContext> rest,Func<TContext,TResult> convert) where TContext:ParserRuleContext{
        var lexer=new PlSqlLexer(CharStreams.fromString(text));
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(new Listener());
        var tokens=new CommonTokenStream(lexer);
        var parser=new PlSqlParser(tokens);
        parser.RemoveErrorListeners();
        // まず速い読み方で読み、読めなければ、全部を調べる読み方で読み直す。速い読み方で読めた形は、同じ木になる。
        parser.Interpreter.PredictionMode=PredictionMode.SLL;
        parser.ErrorHandler=new BailErrorStrategy();
        TContext context;
        try{context=Whole();}catch(ParseCanceledException){
            tokens.Seek(0);
            parser.Reset();
            parser.AddErrorListener(new Listener());
            parser.ErrorHandler=new DefaultErrorStrategy();
            parser.Interpreter.PredictionMode=PredictionMode.LL;
            context=Whole();
        }
        return convert(context);

        TContext Whole(){
            var result=rest(parser,rule(parser));
            if(parser.CurrentToken.Type==PlSqlParser.Eof){return result;}
            // 速い読み方では、続きがあることを、読めなかったことにする。
            throw parser.Interpreter.PredictionMode==PredictionMode.SLL?new ParseCanceledException():Refuse("SQL の続きを読めません: "+parser.CurrentToken.Text);
        }
    }

    // ---- 小さな部品 ----
    /// <summary>子が、書いた種類の物だけでできているかを確かめる。</summary>
    private static void Only(ParserRuleContext context,string what,ReadOnlySpan<int> tokens,params ReadOnlySpan<int> rules){
        for(var index=0;index<context.ChildCount;index++){
            var child=context.GetChild(index);
            if(!(child is ITerminalNode terminal?tokens.Contains(terminal.Symbol.Type):child is ParserRuleContext rule&&rules.Contains(rule.RuleIndex))){throw Refuse(what+"は、まだ変換できません。",context);}
        }
    }
    // 囲まない名前は、大文字にして探す。
    private static string Name(ParserRuleContext context){
        var text=context.GetText();
        return text.StartsWith('"')?text[1..^1].Replace("\"\"","\"",StringComparison.Ordinal):text.ToUpperInvariant();
    }
    private static string Identifier(PlSqlParser.IdentifierContext context)=>context.char_set_name() is null?Name(context):throw Refuse("この名前は読めません。",context);
    private static string Word(ParserRuleContext context,string text){
        // N'…'、'…'、q'[…]'、Nq'[…]'
        var start=text.IndexOf('\'',StringComparison.Ordinal);
        var body=text[(start+1)..^1];
        return text.AsSpan(0,start).IndexOfAny('q','Q')>=0?body.Length>=2?body[1..^1]:throw Refuse("この文字は読めません。",context):body.Replace("''","'",StringComparison.Ordinal);
    }
    private static string Word(PlSqlParser.Quoted_stringContext context)=>Word(context,context.GetText());

    // ---- 問い合わせ ----
    private static OracleQuery Query(PlSqlParser.SubqueryContext context){
        var query=Combined(context.subquery_basic_elements(),context.subquery_operation_part());
        if(context.with_clause() is not{} with){return query;}
        if(with.function_body().Length+with.procedure_body().Length!=0){throw Refuse("WITH の中の関数と手続きは、変換できません。");}
        return query with{Tables=[..with.with_factoring_clause().Select(static item=>{
            if(item.subquery_factoring_clause() is not{} table){throw Refuse("WITH のこの形は、まだ変換できません。",item);}
            if(table.search_clause() is not null||table.cycle_clause() is not null){throw Refuse("自分を読む WITH(再帰)は、まだ変換できません。",table);}
            return new OracleCommonTable(Name(table.query_name()),table.paren_column_list() is{} columns?[..columns.column_list().column_name().Select(Name)]:[],Combined(table.subquery_no_with()));
        })]};
    }
    private static OracleQuery Combined(PlSqlParser.Subquery_no_withContext context)=>Combined(context.subquery_basic_elements(),context.subquery_operation_part());
    // Oracle の UNION、INTERSECT、MINUS は、どれも同じ強さで、左から順に働く。
    private static OracleQuery Combined(PlSqlParser.Subquery_basic_elementsContext first,PlSqlParser.Subquery_operation_partContext[] rest){
        var result=Basic(first);
        foreach(var part in rest){
            var operation=part.UNION() is not null?"UNION":part.INTERSECT() is not null?"INTERSECT":"EXCEPT";
            var all=part.ALL() is not null;
            if(all&&operation!="UNION"){throw Refuse($"{(operation=="EXCEPT"?"MINUS ALL":"INTERSECT ALL")} は、対応する物がありません。");}
            var right=Basic(part.subquery_basic_elements());
            // 最後の SELECT の後ろの並べ替えは、全体に働く。
            result=new OracleSetQuery(operation,all,result,right){Ordered=result.Ordered||right.Ordered,Order=right.Order};
        }
        return result;
    }
    private static OracleQuery Basic(PlSqlParser.Subquery_basic_elementsContext context)=>context.query_block() is{} block?Select(block):Combined(context.subquery_no_with());
    private static OracleSelect Select(PlSqlParser.Query_blockContext context,bool stores=false){
        if(!stores&&context.into_clause() is not null){throw Refuse("INTO は、ここには書けません。",context);}
        if(context.hierarchical_query_clause().Length!=0){throw Refuse("CONNECT BY(階層の問い合わせ)は、まだ変換できません。");}
        if(context.offset_clause() is not null||context.fetch_clause() is not null){throw Refuse("行の数の制限(OFFSET、FETCH)は、まだ変換できません。");}
        Only(context,"SELECT のこの形",[PlSqlParser.SELECT,PlSqlParser.DISTINCT,PlSqlParser.UNIQUE,PlSqlParser.ALL],
            PlSqlParser.RULE_selected_list,PlSqlParser.RULE_from_clause,PlSqlParser.RULE_where_clause,PlSqlParser.RULE_group_by_clause,PlSqlParser.RULE_order_by_clause,PlSqlParser.RULE_into_clause);
        var list=context.selected_list();
        OracleItem[] items=list.ASTERISK() is not null?[new(null,null)]:[..list.select_list_elements().Select(static item=>{
            if(item.ASTERISK() is not null){
                var parts=Table(item.tableview_name());
                return new OracleItem(null,null,parts.Name);
            }
            return new(Expression(item.expression()),item.column_alias() is{} alias?alias.identifier() is{} name?Identifier(name):alias.quoted_string() is{} text?Word(text):throw Refuse("列の名前がありません。",item):null);
        })];
        if(context.group_by_clause().Length>1){throw Refuse("GROUP BY のこの形は、まだ変換できません。",context.group_by_clause()[1]);}
        var group=context.group_by_clause().FirstOrDefault();
        return new(context.DISTINCT() is not null||context.UNIQUE() is not null,items,context.from_clause() is{} from?[..from.table_ref_list().table_ref().Select(Source)]:[],
            context.where_clause() is{} where?where.condition() is{} condition?Condition(condition):throw Refuse("WHERE のこの形は読めません。",where):null,
            group is null?[]:[..group.group_by_elements().Select(static key=>key.expression() is{} expression?Expression(expression):throw Refuse("GROUPING SETS、ROLLUP、CUBE は、まだ変換できません。",key))],
            group?.having_clause() is{} having?Condition(having.condition()):null){Ordered=context.order_by_clause() is not null,Order=context.order_by_clause() is{} order?new(()=>Order(order)):null};
    }

    // ---- FROM ----
    private static (string? Schema,string Name) Table(PlSqlParser.Tableview_nameContext context){
        if(context.AT_SIGN() is not null){throw Refuse("別の DB の表(@)は読めません。",context);}
        Only(context,"表のこの書き方",[PlSqlParser.PERIOD],PlSqlParser.RULE_identifier,PlSqlParser.RULE_id_expression);
        var first=Identifier(context.identifier());
        return context.id_expression() is{} second?(first,Name(second)):(null,first);
    }
    private static OracleSource Source(PlSqlParser.Table_refContext context){
        Only(context,"PIVOT などの、FROM のこの形",[],PlSqlParser.RULE_table_ref_aux,PlSqlParser.RULE_join_clause);
        var result=Source(context.table_ref_aux());
        foreach(var join in context.join_clause()){
            if(join.APPLY() is not null){throw Refuse("APPLY は、まだ変換できません。",join);}
            if(join.NATURAL() is not null){throw Refuse("NATURAL JOIN は、まだ変換できません。結ぶ列を ON に書いてください。",join);}
            Only(join,"結合のこの形",[PlSqlParser.CROSS,PlSqlParser.INNER,PlSqlParser.JOIN],PlSqlParser.RULE_outer_join_type,PlSqlParser.RULE_table_ref_aux,PlSqlParser.RULE_join_on_part,PlSqlParser.RULE_join_using_part);
            var (on,columns)=(join.join_on_part(),join.join_using_part());
            var kind=join.outer_join_type() is{} outer?outer.LEFT() is not null?"LEFT":outer.RIGHT() is not null?"RIGHT":"FULL":"INNER";
            if(on.Length+columns.Length!=(join.CROSS() is null?1:0)){throw Refuse("結合の条件が、1つではありません。",join);}
            result=new OracleJoin(join.CROSS() is null?kind:"CROSS",result,Source(join.table_ref_aux()),on.Length==0?null:Condition(on[0].condition()),columns.Length==0?[]:[..columns[0].paren_column_list().column_list().column_name().Select(Name)]);
        }
        return result;
    }
    private static OracleSource Source(PlSqlParser.Table_ref_auxContext context){
        Only(context,"FROM のこの形",[],PlSqlParser.RULE_table_ref_aux_internal,PlSqlParser.RULE_table_alias);
        var alias=context.table_alias() is{} name?name.identifier() is{} written?Identifier(written):throw Refuse("表のこの別名は読めません。",name):null;
        switch(context.table_ref_aux_internal()){
            case PlSqlParser.Table_ref_aux_internal_oneContext one:{
                Only(one,"PIVOT などの、FROM のこの形",[],PlSqlParser.RULE_dml_table_expression_clause);
                var source=one.dml_table_expression_clause();
                Only(source,"FROM のこの形",[PlSqlParser.LEFT_PAREN,PlSqlParser.RIGHT_PAREN],PlSqlParser.RULE_tableview_name,PlSqlParser.RULE_select_statement,PlSqlParser.RULE_subquery_restriction_clause);
                if(source.tableview_name() is{} table){
                    var (schema,relation)=Table(table);
                    return new OracleTableSource(schema,relation,alias??relation);
                }
                var statement=source.select_statement();
                Only(statement,"行の数の制限など、FROM の中の SELECT のこの形",[],PlSqlParser.RULE_select_only_statement,PlSqlParser.RULE_order_by_clause);
                // 別名の無い問い合わせの列は、列の名前だけで読む。ほかの名前と重ならない名前を付けておく。
                return new OracleDerivedSource(Query(statement.select_only_statement().subquery()),alias??string.Create(CultureInfo.InvariantCulture,$"DERIVED {context.Start.StartIndex}"));
            }
            case PlSqlParser.Table_ref_aux_internal_twoContext two when alias is null&&two.subquery_operation_part().Length==0&&two.pivot_clause() is null&&two.unpivot_clause() is null:return Source(two.table_ref());
        }
        throw Refuse("FROM のこの形は、まだ変換できません。",context);
    }

    // ---- 条件 ----
    private static OracleExpression Condition(PlSqlParser.ConditionContext context){
        Only(context,"条件のこの形",[],PlSqlParser.RULE_expression);
        return Expression(context.expression());
    }
    private static OracleExpression Expression(PlSqlParser.ExpressionContext context)=>context.logical_expression() is{} logical?Logical(logical):throw Refuse("CURSOR の式は、変換できません。",context);
    private static OracleExpression Logical(PlSqlParser.Logical_expressionContext context)=>context.unary_logical_expression() is{} single?Unary(single)
        :new OracleBinary(context.AND() is not null?"AND":"OR",Logical(context.logical_expression(0)),Logical(context.logical_expression(1)));
    private static OracleExpression Unary(PlSqlParser.Unary_logical_expressionContext context){
        var result=Multiset(context.multiset_expression());
        if(context.unary_logical_operation() is{} test){
            if(test.logical_operation() is not{ChildCount:1} what||what.NULL_() is null){throw Refuse("IS の後ろは、NULL だけを変換できます。",context);}
            result=new OracleIsNull(result,test.NOT() is not null);
        }
        return context.NOT() is null?result:new OracleNot(result);
    }
    private static OracleExpression Multiset(PlSqlParser.Multiset_expressionContext context){
        Only(context,"入れ子の表の計算",[],PlSqlParser.RULE_relational_expression);
        return Relational(context.relational_expression());
    }
    private static OracleExpression Relational(PlSqlParser.Relational_expressionContext context){
        if(context.compound_expression() is{} single){return Compound(single);}
        var left=Relational(context.relational_expression(0));
        if(context.in_elements() is{} items){return In(left,items,context.NOT() is not null);}
        var operation=context.relational_operator().GetText();
        return new OracleBinary(operation is "!=" or "^=" or "~="?"<>":operation,left,Relational(context.relational_expression(1)));
    }
    private static OracleExpression In(OracleExpression operand,PlSqlParser.In_elementsContext context,bool not)=>context.subquery() is{} query?new OracleInQuery(operand,Query(query),not)
        :context.concatenation() is{Length:>0} items?new OracleInList(operand,[..items.Select(Concatenation)],not)
        :context.constant() is{} constant?new OracleInList(operand,[Constant(constant)],not):throw Refuse("IN の後ろのこの形は、変換できません。",context);
    private static OracleExpression Compound(PlSqlParser.Compound_expressionContext context){
        var parts=context.concatenation();
        var operand=Concatenation(parts[0]);
        var not=context.NOT() is not null;
        if(context.in_elements() is{} items){return In(operand,items,not);}
        if(context.between_elements() is{} range){return new OracleBetween(operand,Concatenation(range.concatenation(0)),Concatenation(range.concatenation(1)),not);}
        if(parts.Length==1){return operand;}
        if(context.LIKE() is null){throw Refuse("LIKEC、LIKE2、LIKE4 は、文字の数え方が違うため、変換できません。",context);}
        return new OracleLike(operand,Concatenation(parts[1]),parts.Length==3?Concatenation(parts[2]):null,not);
    }

    // ---- 計算 ----
    private static OracleExpression Concatenation(PlSqlParser.ConcatenationContext context){
        if(context.model_expression() is{} single){
            Only(context,"時間帯の指定(AT)と、INTERVAL の計算",[],PlSqlParser.RULE_model_expression);
            Only(single,"MODEL の式",[PlSqlParser.MINUS_SIGN,PlSqlParser.PLUS_SIGN],PlSqlParser.RULE_unary_expression);
            var unary=single.unary_expression();
            Only(unary,"PRIOR などの、値のこの形",[],PlSqlParser.RULE_unary_expression_core);
            var value=Core(unary.unary_expression_core());
            return single.MINUS_SIGN() is null?value:new OracleMinus(value);
        }
        if(context.COLLATE() is not null){
            // 文字の番号で比べる指定は、書かないときと同じ。CHAR の後ろの空白の扱いも変わらない。
            return context.column_collation_name().GetText().Trim('"').Equals("BINARY",StringComparison.OrdinalIgnoreCase)?Concatenation(context.concatenation(0)):throw Refuse("COLLATE は、BINARY だけを変換できます。",context);
        }
        var operation=context.BAR().Length!=0?"||":context.op.Text;
        if(operation is not("||" or "+" or "-" or "*" or "/")){throw Refuse($"計算 {operation} は、SQL では使えません。",context);}
        return new OracleBinary(operation,Concatenation(context.concatenation(0)),Concatenation(context.concatenation(1)));
    }
    private static OracleExpression Core(PlSqlParser.Unary_expression_coreContext context){
        if(context.case_expression() is{} choice){return Case(choice);}
        if(context.quantified_expression() is{} quantified){
            return quantified.EXISTS() is not null&&quantified.select_only_statement() is{} query?new OracleExists(Query(query.subquery())):throw Refuse("SOME、ANY、ALL は、まだ変換できません。",context);
        }
        if(context.standard_function() is{} function){return Function(function);}
        return context.atom() is{} atom?Atom(atom):throw Refuse("この式は、まだ変換できません。",context);
    }
    private static OracleCase Case(PlSqlParser.Case_expressionContext context){
        if(context.searched_case_expression() is{} searched){
            return new(null,[..searched.searched_case_when_part_expression().Select(static part=>(Expression(part.expression(0)),Expression(part.expression(1))))],Otherwise(searched.case_else_part_expression()));
        }
        var simple=context.simple_case_expression();
        return new(Expression(simple.expression()),[..simple.simple_case_when_part_expression().Select(static part=>{
            Only(part,"CASE の WHEN のこの形",[PlSqlParser.WHEN,PlSqlParser.THEN],PlSqlParser.RULE_expression);
            return part.expression() is{Length:2} pair?(Expression(pair[0]),Expression(pair[1])):throw Refuse("CASE の WHEN に値を並べる形は、まだ変換できません。",part);
        })],Otherwise(simple.case_else_part_expression()));

        static OracleExpression? Otherwise(PlSqlParser.Case_else_part_expressionContext? part)=>part is null?null:Expression(part.expression());
    }
    private static OracleExpression Atom(PlSqlParser.AtomContext context){
        if(context.constant() is{} constant){return Constant(constant);}
        if(context.general_element() is{} element){
            var value=Element(element);
            return context.outer_join_sign() is null?value:value is OracleName name?name with{Optional=true}:throw Refuse("(+) は、列にだけ付けられます。",context);
        }
        if(context.subquery() is{} query){return new OracleScalarQuery(Query(query));}
        if(context.expression() is{} inner&&context.general_element_part().Length==0){return Expression(inner);}
        throw Refuse(context.expressions_() is not null?"値を組にして比べる形は、まだ変換できません。":"この値は、まだ変換できません。",context);
    }
    private static OracleExpression Element(PlSqlParser.General_elementContext context){
        // a.b.c は、入れ子で読まれることがある。
        var parts=new List<PlSqlParser.General_element_partContext>();
        Collect(context);
        foreach(var part in parts){Only(part,"この名前の形",[],PlSqlParser.RULE_id_expression,PlSqlParser.RULE_function_argument);}
        if(parts.All(static part=>part.function_argument().Length==0)){return new OracleName([..parts.Select(static part=>Name(part.id_expression()))]);}
        if(parts is not [var call]||call.function_argument() is not [var list]){throw Refuse("パッケージの関数などの、この呼び出しは、まだ変換できません。",context);}
        return new OracleCall(Name(call.id_expression()),Arguments(list));

        void Collect(PlSqlParser.General_elementContext at){
            foreach(var inner in at.children){
                if(inner is PlSqlParser.General_elementContext nested){Collect(nested);}
                else if(inner is PlSqlParser.General_element_partContext part){parts.Add(part);}
            }
        }
    }
    private static OracleExpression[] Arguments(PlSqlParser.Function_argumentContext context){
        Only(context,"KEEP の付いた呼び出し",[PlSqlParser.LEFT_PAREN,PlSqlParser.RIGHT_PAREN,PlSqlParser.COMMA],PlSqlParser.RULE_argument);
        return [..context.argument().Select(static argument=>{
            Only(argument,"名前を付けた引数",[],PlSqlParser.RULE_expression);
            return Expression(argument.expression());
        })];
    }
    private static OracleExpression Constant(PlSqlParser.ConstantContext context){
        if(context.numeric() is{} number){
            var text=number.GetText();
            return text[^1] is 'd' or 'D' or 'f' or 'F'?new OracleLiteral(OracleLiteralKind.Double,text[..^1]):new OracleLiteral(OracleLiteralKind.Number,text);
        }
        if(context.NULL_() is not null){return new OracleLiteral(OracleLiteralKind.Null);}
        if(context.TRUE() is not null){return new OracleLiteral(OracleLiteralKind.True);}
        if(context.FALSE() is not null){return new OracleLiteral(OracleLiteralKind.False);}
        if(context.quoted_string() is [var only]){
            var text=Word(only);
            if(context.INTERVAL() is not null){
                return context.ChildCount==3?new OracleInterval(text.Trim(),context.GetChild(2).GetText().ToUpperInvariant()):throw Refuse("INTERVAL は、単位が1つの形だけを変換できます。",context);
            }
            if(context.ChildCount==1){return text.Length==0?new OracleLiteral(OracleLiteralKind.Null,"''"):new OracleLiteral(OracleLiteralKind.Text,text);}
            if(context.ChildCount==2&&(context.DATE() is not null||context.TIMESTAMP() is not null)){return new OracleLiteral(context.DATE() is not null?OracleLiteralKind.Date:OracleLiteralKind.Timestamp,text);}
        }
        throw Refuse("この値は、まだ変換できません。",context);
    }

    // ---- 決まった関数 ----
    private static OracleExpression Function(PlSqlParser.Standard_functionContext context){
        ParserRuleContext function=context.string_function() is{} text?text:context.numeric_function_wrapper() is{ChildCount:1} number?number.numeric_function():context.other_function() is{} other?other:throw Refuse("この関数は、まだ変換できません。",context);
        var name=function.Start.Text.ToUpperInvariant();
        switch(function){
            case PlSqlParser.String_functionContext when name=="TRIM":return Trim((PlSqlParser.String_functionContext)function);
            // SQL%ROWCOUNT、カーソル%FOUND など。
            case PlSqlParser.Other_functionContext special when special.cursor_name() is{} cursor:return new OracleCall(special.GetChild(1).GetText().ToUpperInvariant(),[new OracleName(Named(cursor))]);
            case PlSqlParser.Other_functionContext special when special.CAST() is not null:return Cast(special);
            case PlSqlParser.Other_functionContext special when special.EXTRACT() is not null&&special.regular_id() is{} part&&special.concatenation() is [var operand]:return new OracleCall("EXTRACT_"+Name(part),[Concatenation(operand)]);
        }
        var arguments=new List<OracleExpression>();
        var (distinct,star)=(false,false);
        OracleWindow? over=null;
        Add(function,true);
        return new OracleCall(name,[..arguments],distinct,star){Over=over};

        // 引数の並び。知らない部分があれば、関数の意味が変わるので断る。
        void Add(ParserRuleContext at,bool first){
            for(var index=0;index<at.ChildCount;index++){
                switch(at.GetChild(index)){
                    case ITerminalNode terminal:
                        if(index==0&&first){break;}
                        switch(terminal.Symbol.Type){
                            case PlSqlParser.LEFT_PAREN or PlSqlParser.RIGHT_PAREN or PlSqlParser.COMMA or PlSqlParser.ALL:break;
                            case PlSqlParser.DISTINCT or PlSqlParser.UNIQUE:distinct=true;break;
                            case PlSqlParser.ASTERISK:star=true;break;
                            case PlSqlParser.UNSIGNED_INTEGER:arguments.Add(new OracleLiteral(OracleLiteralKind.Number,terminal.GetText()));break;
                            default:throw Refuse($"{name} のこの形は、まだ変換できません。",context);
                        }
                        break;
                    case PlSqlParser.ExpressionContext item:arguments.Add(Expression(item));break;
                    case PlSqlParser.ConcatenationContext item:arguments.Add(Concatenation(item));break;
                    case PlSqlParser.Expressions_Context list:arguments.AddRange(list.expression().Select(Expression));break;
                    case PlSqlParser.Table_elementContext item when item.char_set_name() is null:arguments.Add(new OracleName([..item.id_expression().Select(Name)]));break;
                    case PlSqlParser.Standard_functionContext item:arguments.Add(Function(item));break;
                    case PlSqlParser.Quoted_stringContext item:arguments.Add(Word(item) is{Length:>0} word?new OracleLiteral(OracleLiteralKind.Text,word):new OracleLiteral(OracleLiteralKind.Null));break;
                    case PlSqlParser.NumericContext item:arguments.Add(new OracleLiteral(OracleLiteralKind.Number,item.GetText()));break;
                    case PlSqlParser.Over_clause_keywordContext when index==0&&first:break;
                    case PlSqlParser.Function_argument_analyticContext list when list.keep_clause() is null&&list.respect_or_ignore_nulls().Length==0:
                        foreach(var argument in list.argument()){
                            Only(argument,"名前を付けた引数",[],PlSqlParser.RULE_expression);
                            arguments.Add(Expression(argument.expression()));
                        }
                        break;
                    case PlSqlParser.Within_or_over_clause_keywordContext when index==0&&first:break;
                    // RANK() のように、引数の無い括弧。
                    case PlSqlParser.Function_argumentContext list when list.argument().Length==0&&list.keep_clause() is null:break;
                    case PlSqlParser.Within_or_over_partContext{ChildCount:1} part when over is null:over=Window(part.over_clause());break;
                    case PlSqlParser.Over_clauseContext clause when over is null:over=Window(clause);break;
                    case PlSqlParser.Respect_or_ignore_nullsContext nulls when nulls.RESPECT() is not null:break;
                    case PlSqlParser.Respect_or_ignore_nullsContext:throw Refuse("IGNORE NULLS(NULL の行を飛ばす指定)は、まだ変換できません。",context);
                    case PlSqlParser.Keep_clauseContext:throw Refuse("KEEP(並べた端の行だけの集計)は、まだ変換できません。",context);
                    default:throw Refuse($"関数 {name} のこの形は、まだ変換できません。",context);
                }
            }
        }
    }
    private static OracleWindow Window(PlSqlParser.Over_clauseContext context){
        Only(context,"OVER のこの形",[PlSqlParser.OVER,PlSqlParser.LEFT_PAREN,PlSqlParser.RIGHT_PAREN],PlSqlParser.RULE_query_partition_clause,PlSqlParser.RULE_order_by_clause,PlSqlParser.RULE_windowing_clause);
        var partition=context.query_partition_clause();
        if(partition?.subquery() is not null){throw Refuse("PARTITION BY に問い合わせを書く形は、変換できません。",context);}
        return new(partition?.expressions_()?.expression().Select(Expression).ToArray()??[],context.order_by_clause() is{} order?Order(order):[],context.windowing_clause() is{} frame?Frame(frame):null);
    }
    private static OracleFrame Frame(PlSqlParser.Windowing_clauseContext context){
        var rows=context.windowing_type().ROWS() is not null;
        var edges=context.windowing_elements();
        var first=Edge(edges[0],true);
        return new(rows,first,edges.Length>1?Edge(edges[1],false):0);

        int? Edge(PlSqlParser.Windowing_elementsContext edge,bool start){
            if(edge.CURRENT() is not null){return 0;}
            var following=edge.GetChild(edge.ChildCount-1).GetText().Equals("FOLLOWING",StringComparison.OrdinalIgnoreCase);
            // 文法は UNBOUNDED FOLLOWING を、UNBOUNDED という名前の値として読む。端の値には、列を書けない。
            if(edge.UNBOUNDED() is not null||edge.concatenation().GetText().Equals("UNBOUNDED",StringComparison.OrdinalIgnoreCase)){return start!=following?null:throw Refuse("OVER の範囲の端が、逆の向きです。",context);}
            if(!rows){throw Refuse("OVER の範囲を、値の差(RANGE 数 PRECEDING)で書く形は、まだ変換できません。",context);}
            return Concatenation(edge.concatenation()) is OracleLiteral{Kind:OracleLiteralKind.Number,Text:var text}&&int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var count)?following?count:-count
                :throw Refuse("OVER の範囲の行の数は、決まった整数だけを変換できます。",context);
        }
    }
    private static OracleCall Trim(PlSqlParser.String_functionContext context){
        var name=context.LEADING() is not null?"LTRIM":context.TRAILING() is not null?"RTRIM":"TRIM";
        var operand=Concatenation(context.concatenation());
        return new(name,context.expression() is [var letters]?[operand,Expression(letters)]:[operand]);
    }
    private static OracleCast Cast(PlSqlParser.Other_functionContext context){
        Only(context,"CAST のこの形",[PlSqlParser.CAST,PlSqlParser.LEFT_PAREN,PlSqlParser.RIGHT_PAREN,PlSqlParser.AS],PlSqlParser.RULE_concatenation,PlSqlParser.RULE_type_spec);
        if(context.type_spec().datatype() is not{} type||type.native_datatype_element() is not{} name){throw Refuse("利用者が作った型への CAST は、変換できません。",context);}
        Only(type,"CAST のこの型",[],PlSqlParser.RULE_native_datatype_element,PlSqlParser.RULE_precision_part);
        int?[] sizes=[null,null];
        var bytes=true;
        if(type.precision_part() is{} size){
            var numbers=size.children.Where(static child=>child is PlSqlParser.NumericContext or PlSqlParser.Numeric_negativeContext||child is ITerminalNode{Symbol.Type:PlSqlParser.ASTERISK}).ToArray();
            for(var index=0;index<numbers.Length;index++){
                sizes[index]=numbers[index] is ITerminalNode?38:int.TryParse(numbers[index].GetText(),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)?value:throw Refuse("CAST の桁を読めません。",context);
            }
            bytes=size.CHAR() is null;
        }
        return new(Concatenation(context.concatenation(0)),name.GetText().ToUpperInvariant(),sizes[0],sizes[1],bytes);
    }
}
