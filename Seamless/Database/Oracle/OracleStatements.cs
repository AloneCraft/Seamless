using System.Globalization;
using Antlr4.Runtime;
using Seamless.Database.Oracle.Syntax;

namespace Seamless.Database.Oracle;

/// <summary>宣言に書いた型。</summary>
/// <param name="Anchor">「表.列%TYPE」か「変数%TYPE」の、% の前の名前。書いてあれば、ほかは使わない。</param>
internal sealed record OracleDeclaredType(string Name,int? First=null,int? Second=null,bool CountsCharacters=false,bool Zoned=false,string[]? Anchor=null);
internal sealed record OracleDeclaration(string Name,OracleDeclaredType Type,bool Constant,bool Required,OracleExpression? Default);
/// <param name="Mode">IN、OUT、INOUT のどれか。</param>
internal sealed record OraclePlParameter(string Name,string Mode,OracleExpression? Default);

// 読み取った文。
internal abstract record OraclePlStatement;
internal sealed record OracleNothing:OraclePlStatement;
internal sealed record OracleAssignment(string[] Target,OracleExpression Value):OraclePlStatement;
internal sealed record OracleReturn(OracleExpression? Value):OraclePlStatement;
internal sealed record OracleIf((OracleExpression Condition,OraclePlStatement[] Statements)[] Branches,OraclePlStatement[]? Else):OraclePlStatement;
/// <summary>CASE 文。当てはまらず ELSE も無いときは、エラーになる。</summary>
internal sealed record OracleChoice(OracleExpression? Input,(OracleExpression When,OraclePlStatement[] Statements)[] Branches,OraclePlStatement[]? Else):OraclePlStatement;
/// <summary>LOOP、WHILE、数の FOR、問い合わせの FOR のどれか。</summary>
/// <param name="While">WHILE の条件。</param>
/// <param name="Name">FOR の変数。</param>
internal sealed record OracleLoop(string? Label,OracleExpression? While,string? Name,bool Reverse,OracleExpression? Low,OracleExpression? High,OracleQuery? Query,OraclePlStatement[] Statements):OraclePlStatement{
    /// <summary>宣言したカーソルを回すときの、カーソルの名前と引数。</summary>
    internal (string[] Name,OracleExpression[] Arguments)? Cursor{get;init;}
}
/// <summary>EXIT か CONTINUE。</summary>
internal sealed record OracleJump(bool Again,string? Label,OracleExpression? When):OraclePlStatement;
internal sealed record OracleHandler(string[] Names,OraclePlStatement[] Statements);
internal sealed record OracleBlock(string? Label,OracleDeclaration[] Declarations,OraclePlStatement[] Statements,OracleHandler[] Handlers):OraclePlStatement{
    /// <summary>自分で作った例外の名前と、付けた番号。番号が無ければ null。</summary>
    internal (string Name,int? Number)[] Exceptions{get;init;}=[];
    internal OracleCursor[] Cursors{get;init;}=[];
}
/// <summary>宣言したカーソル。</summary>
internal sealed record OracleCursor(string Name,OracleDeclaration[] Parameters,OracleQuery Query);
/// <summary>RAISE。名前が無ければ、受け止めた例外をもう一度起こす。</summary>
internal sealed record OracleRaise(string? Name):OraclePlStatement;
internal sealed record OracleCallStatement(string[] Name,(string? Name,OracleExpression Value)[] Arguments):OraclePlStatement;
/// <param name="Columns">列。書いていなければ空。</param>
/// <param name="Values">VALUES の値。SELECT から足すなら null。</param>
/// <param name="Returning">RETURNING の列と、受け取る変数。</param>
internal sealed record OracleInsert(OracleTableSource Table,string[] Columns,OracleExpression[]? Values,OracleQuery? Query,(OracleExpression Value,string[] Target)[] Returning):OraclePlStatement;
internal sealed record OracleUpdate(OracleTableSource Table,(string Column,OracleExpression Value)[] Assignments,OracleExpression? Where):OraclePlStatement;
internal sealed record OracleDelete(OracleTableSource Table,OracleExpression? Where):OraclePlStatement;
/// <param name="Kind">COMMIT、ROLLBACK、SAVEPOINT、ROLLBACK TO のどれか。</param>
internal sealed record OracleTransaction(string Kind,string? Name=null):OraclePlStatement;
/// <summary>カーソルを開く。</summary>
/// <param name="Query">「FOR 問い合わせ」の問い合わせ。</param>
internal sealed record OracleOpen(string[] Cursor,OracleExpression[] Arguments,OracleQuery? Query):OraclePlStatement;
internal sealed record OracleFetchRow(string[] Cursor,string[][] Targets):OraclePlStatement;
internal sealed record OracleClose(string[] Cursor):OraclePlStatement;
/// <summary>SELECT … INTO。</summary>
internal sealed record OracleFetch(OracleSelect Query,string[][] Targets):OraclePlStatement;
/// <summary>手続きか関数の定義。</summary>
internal sealed record OracleDefinition(string Name,bool IsFunction,OraclePlParameter[] Parameters,OracleBlock Body);

internal static partial class OracleSyntaxTree{
    /// <summary>手続きか関数の定義を読む。目録の文字は、CREATE の後ろから始まる。</summary>
    internal static OracleDefinition Function(string text)=>Read("CREATE "+text,static parser=>parser.create_function_body(),Ended,static context=>{
        Only(context,"関数のこの定義",[PlSqlParser.CREATE,PlSqlParser.EDITIONABLE,PlSqlParser.NONEDITIONABLE,PlSqlParser.FUNCTION,PlSqlParser.LEFT_PAREN,PlSqlParser.RIGHT_PAREN,PlSqlParser.COMMA,PlSqlParser.RETURN,PlSqlParser.IS,PlSqlParser.AS,PlSqlParser.DECLARE,PlSqlParser.DETERMINISTIC],
            PlSqlParser.RULE_function_name,PlSqlParser.RULE_parameter,PlSqlParser.RULE_type_spec,PlSqlParser.RULE_seq_of_declare_specs,PlSqlParser.RULE_body,PlSqlParser.RULE_parallel_enable_clause,PlSqlParser.RULE_result_cache_clause,PlSqlParser.RULE_invoker_rights_clause);
        Rights(context.invoker_rights_clause());
        return new OracleDefinition(Last(context.function_name()),true,[..context.parameter().Select(Parameter)],Body(null,context.seq_of_declare_specs()?.declare_spec(),context.body()));
    });
    /// <summary>手続きの定義を読む。</summary>
    internal static OracleDefinition Procedure(string text)=>Read("CREATE "+text,static parser=>parser.create_procedure_body(),Ended,static context=>{
        Only(context,"手続きのこの定義",[PlSqlParser.CREATE,PlSqlParser.EDITIONABLE,PlSqlParser.NONEDITIONABLE,PlSqlParser.PROCEDURE,PlSqlParser.LEFT_PAREN,PlSqlParser.RIGHT_PAREN,PlSqlParser.COMMA,PlSqlParser.IS,PlSqlParser.AS,PlSqlParser.DECLARE,PlSqlParser.DETERMINISTIC],
            PlSqlParser.RULE_procedure_name,PlSqlParser.RULE_parameter,PlSqlParser.RULE_seq_of_declare_specs,PlSqlParser.RULE_body,PlSqlParser.RULE_invoker_rights_clause);
        if(context.invoker_rights_clause() is{} rights){Rights(rights);}
        return new OracleDefinition(Last(context.procedure_name()),false,[..context.parameter().Select(Parameter)],Body(null,context.seq_of_declare_specs()?.declare_spec(),context.body()));
    });
    private static TContext Ended<TContext>(PlSqlParser parser,TContext context){
        while(parser.CurrentToken.Type is PlSqlParser.SEMICOLON or PlSqlParser.SOLIDUS){parser.TokenStream.Consume();}
        return context;
    }
    private static void Rights(params ReadOnlySpan<PlSqlParser.Invoker_rights_clauseContext> clauses){
        foreach(var clause in clauses){
            if(clause.CURRENT_USER() is not null){throw Refuse("呼んだ利用者の権限で動く指定(AUTHID CURRENT_USER)があります。読む表が、呼んだ利用者で変わります。");}
        }
    }
    private static string Last(ParserRuleContext context)=>Name((ParserRuleContext)context.GetChild(context.ChildCount-1));
    private static OraclePlParameter Parameter(PlSqlParser.ParameterContext context){
        var (reads,writes)=(context.IN().Length!=0||context.INOUT().Length!=0,context.OUT().Length!=0||context.INOUT().Length!=0);
        return new(Identifier(context.parameter_name().identifier()),writes?reads?"INOUT":"OUT":"IN",context.default_value_part() is{} value?Expression(value.expression()):null);
    }

    // ---- 宣言 ----
    private static OracleBlock Body(string? label,PlSqlParser.Declare_specContext[]? declarations,PlSqlParser.BodyContext context){
        var variables=new List<OracleDeclaration>();
        var exceptions=new List<(string Name,int? Number)>();
        var cursors=new List<OracleCursor>();
        foreach(var declaration in declarations??[]){
            if(declaration.variable_declaration() is{} variable){
                // 後の変数の始めの値が、カーソルの宣言より前に決まるとは限らない。変数は書いた順に入れ、カーソルの問い合わせは開くときに読む。
                variables.Add(new(Identifier(variable.identifier()),Type(variable.type_spec()),variable.CONSTANT() is not null,variable.NULL_() is not null&&variable.NOT() is not null,variable.default_value_part() is{} value?Expression(value.expression()):null));
            }else if(declaration.exception_declaration() is{} exception){exceptions.Add((Identifier(exception.identifier()),null));}
            else if(declaration.cursor_declaration() is{} cursor){cursors.Add(Cursor(cursor));}
            else if(declaration.pragma_declaration() is{} pragma&&pragma.EXCEPTION_INIT() is not null){
                var at=exceptions.FindIndex(item=>item.Name==ExceptionName(pragma.exception_name()));
                if(at<0||!int.TryParse(pragma.numeric_negative().GetText(),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var number)){throw Refuse("PRAGMA EXCEPTION_INIT のこの形は、変換できません。",pragma);}
                exceptions[at]=(exceptions[at].Name,number);
            }else{
                throw Refuse(declaration.pragma_declaration() is{} other?other.AUTONOMOUS_TRANSACTION() is not null?"呼び出し元と別の取引で動く指定(AUTONOMOUS_TRANSACTION)は、変換できません。":"PRAGMA は、まだ変換できません。"
                    :declaration.procedure_body() is not null||declaration.function_body() is not null?"中で宣言した手続きと関数は、まだ変換できません。":"この宣言は、まだ変換できません。",declaration);
            }
        }
        return new(label,[..variables],Statements(context.seq_of_statements()),
            [..context.exception_handler().Select(static handler=>new OracleHandler([..handler.exception_name().Select(ExceptionName)],Statements(handler.seq_of_statements())))]){Exceptions=[..exceptions],Cursors=[..cursors]};
    }
    private static string ExceptionName(PlSqlParser.Exception_nameContext context)=>context.ChildCount==1?Identifier(context.identifier()):throw Refuse("パッケージの例外は、変換できません。",context);
    private static OracleCursor Cursor(PlSqlParser.Cursor_declarationContext context){
        if(context.select_statement() is not{} select){throw Refuse("問い合わせの無いカーソルの宣言は、変換できません。",context);}
        return new(Identifier(context.identifier()),[..context.parameter_spec().Select(static parameter=>parameter.default_value_part() is null&&parameter.type_spec() is{} type
            ?new OracleDeclaration(Identifier(parameter.parameter_name().identifier()),Type(type),false,false,null):throw Refuse("カーソルの引数のこの形は、変換できません。",parameter))],Whole(select));
    }
    private static OracleDeclaredType Type(PlSqlParser.Type_specContext context){
        if(context.datatype() is not{} type){
            if(context.PERCENT_TYPE() is null&&!context.GetText().Equals("SYS_REFCURSOR",StringComparison.OrdinalIgnoreCase)||context.REF() is not null){throw Refuse(context.PERCENT_ROWTYPE() is not null?"1行を持つ変数(%ROWTYPE)は、まだ変換できません。":"利用者が作った型の変数は、変換できません。",context);}
            var name=context.type_name();
            // カーソルの変数の型。
            if(name.GetText().Equals("SYS_REFCURSOR",StringComparison.OrdinalIgnoreCase)){return new("SYS_REFCURSOR");}
            Only(name,"この型の名前",[PlSqlParser.PERIOD],PlSqlParser.RULE_id_expression);
            return new("",Anchor:[..name.id_expression().Select(Name)]);
        }
        Only(type,"この型",[PlSqlParser.WITH,PlSqlParser.LOCAL,PlSqlParser.TIME,PlSqlParser.ZONE],PlSqlParser.RULE_native_datatype_element,PlSqlParser.RULE_precision_part);
        if(type.LOCAL() is not null){throw Refuse("WITH LOCAL TIME ZONE の型は、変換できません。",context);}
        int?[] sizes=[null,null];
        if(type.precision_part() is{} size){
            var numbers=size.children.Where(static child=>child is PlSqlParser.NumericContext or PlSqlParser.Numeric_negativeContext).ToArray();
            for(var index=0;index<numbers.Length;index++){sizes[index]=int.TryParse(numbers[index].GetText(),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)?value:throw Refuse("型の桁を読めません。",context);}
            if(size.ASTERISK() is not null){throw Refuse("型の桁の * は、変換できません。",context);}
        }
        return new(string.Join(' ',Enumerable.Range(0,type.native_datatype_element().ChildCount).Select(index=>type.native_datatype_element().GetChild(index).GetText().ToUpperInvariant())),sizes[0],sizes[1],type.precision_part()?.CHAR() is not null,type.ZONE() is not null);
    }

    // ---- 文 ----
    private static OraclePlStatement[] Statements(PlSqlParser.Seq_of_statementsContext context){
        var result=new List<OraclePlStatement>();
        string? label=null;
        foreach(var child in context.children){
            switch(child){
                case PlSqlParser.Label_declarationContext written:
                    label=Name(written.label_name());
                    break;
                case PlSqlParser.StatementContext statement:
                    result.Add(Statement(statement,label));
                    label=null;
                    break;
                case Antlr4.Runtime.Tree.ITerminalNode:break;
                case ParserRuleContext other:throw Refuse("この文は、まだ変換できません。",other);
            }
        }
        return [..result];
    }
    private static OraclePlStatement Statement(PlSqlParser.StatementContext context,string? label){
        switch(context.GetChild(0)){
            case PlSqlParser.Null_statementContext:return new OracleNothing();
            case PlSqlParser.BodyContext body:return Body(label,null,body);
            case PlSqlParser.BlockContext block:return Body(label,block.declare_spec(),block.body());
            case PlSqlParser.Assignment_statementContext assignment:
                return new OracleAssignment(assignment.general_element() is{} element?Target(element):throw Refuse("この代入は、変換できません。",assignment),Expression(assignment.expression()));
            case PlSqlParser.Return_statementContext exit:return new OracleReturn(exit.expression() is{} value?Expression(value):null);
            case PlSqlParser.If_statementContext branch:
                return new OracleIf([(Condition(branch.condition()),Statements(branch.seq_of_statements())),..branch.elsif_part().Select(static part=>(Condition(part.condition()),Statements(part.seq_of_statements())))],branch.else_part() is{} otherwise?Statements(otherwise.seq_of_statements()):null);
            case PlSqlParser.Case_statementContext{} choice when choice.searched_case_statement() is{} searched:
                return new OracleChoice(null,[..searched.searched_case_when_part_statement().Select(static part=>(Expression(part.expression()),Statements(part.seq_of_statements())))],searched.case_else_part_statement() is{} unmatched?Statements(unmatched.seq_of_statements()):null);
            case PlSqlParser.Case_statementContext choice:{
                var simple=choice.simple_case_statement();
                return new OracleChoice(Expression(simple.expression()),[..simple.simple_case_when_part_statement().Select(static part=>{
                    Only(part,"CASE の WHEN のこの形",[PlSqlParser.WHEN,PlSqlParser.THEN],PlSqlParser.RULE_expression,PlSqlParser.RULE_seq_of_statements);
                    return (Expression(part.expression(0)),Statements(part.seq_of_statements()));
                })],simple.case_else_part_statement() is{} last?Statements(last.seq_of_statements()):null);
            }
            case PlSqlParser.Loop_statementContext loop:return Loop(loop,loop.label_declaration() is{} own?Name(own.label_name()):label);
            case PlSqlParser.Exit_statementContext leave:return Jump(false,leave.label_name(),leave.condition());
            case PlSqlParser.Continue_statementContext again:return Jump(true,again.label_name(),again.condition());
            case PlSqlParser.Raise_statementContext raise:return new OracleRaise(raise.exception_name() is{} raised?ExceptionName(raised):null);
            case PlSqlParser.Call_statementContext call:return Called(call);
            case PlSqlParser.Sql_statementContext{} sql when sql.data_manipulation_language_statements() is{} change:
                if(change.select_statement() is{} select){return Fetch(select);}
                if(change.insert_statement() is{} insert){return Insert(insert);}
                if(change.update_statement() is{} update){return Update(update);}
                if(change.delete_statement() is{} delete){return Delete(delete);}
                throw Refuse(change.merge_statement() is not null?"MERGE は、まだ変換できません。":"この文は、変換できません。",change);
            case PlSqlParser.Sql_statementContext{} sql when sql.transaction_control_statements() is{} control:return Transaction(control);
            case PlSqlParser.Sql_statementContext{} sql when sql.cursor_manipulation_statements() is{} moved:return Moved(moved);
        }
        throw Refuse(context.GetChild(0) switch{
            PlSqlParser.Goto_statementContext=>"GOTO は、変換できません。",
            PlSqlParser.Sql_statementContext sql when sql.execute_immediate() is not null=>"文字から作った SQL(EXECUTE IMMEDIATE)は、変換できません。",
            _=>"この文は、まだ変換できません。"
        },context);

        static OracleJump Jump(bool again,PlSqlParser.Label_nameContext? outer,PlSqlParser.ConditionContext? when)=>new(again,outer is null?null:Name(outer),when is null?null:Condition(when));
    }
    private static string[] Target(PlSqlParser.General_elementContext context)=>Element(context) is OracleName{Optional:false} name?name.Parts:throw Refuse("変数のほかの所への代入は、まだ変換できません。",context);
    private static OracleLoop Loop(PlSqlParser.Loop_statementContext context,string? label){
        var body=Statements(context.seq_of_statements());
        if(context.condition() is{} condition){return new(label,Condition(condition),null,false,null,null,null,body);}
        if(context.cursor_loop_param() is not{} range){return new(label,null,null,false,null,null,null,body);}
        if(range.index_name() is{} index){return new(label,null,Last(index),range.REVERSE() is not null,Concatenation(range.lower_bound().concatenation()),Concatenation(range.upper_bound().concatenation()),null,body);}
        var record=Last(range.record_name());
        return range.select_statement() is{} select?new(label,null,record,false,null,null,Whole(select),body)
            :new OracleLoop(label,null,record,false,null,null,null,body){Cursor=Opened(range.cursor_name(),range.expressions_())};
    }
    // カーソルの名前の後ろの引数は、名前の一部として読まれることがある。
    private static (string[] Name,OracleExpression[] Arguments) Opened(PlSqlParser.Cursor_nameContext context,PlSqlParser.Expressions_Context? arguments)=>
        context.general_element() is{} element&&Element(element) is OracleCall call?([call.Name],call.Arguments):(Named(context),[..arguments?.expression().Select(Expression)??[]]);
    private static string[] Named(PlSqlParser.Cursor_nameContext context)=>context.general_element() is{} element?Target(element):throw Refuse("このカーソルは、変換できません。",context);

    // ---- 書き込み ----
    private static OracleTableSource Written(PlSqlParser.General_table_refContext context){
        if(context.ONLY() is not null||context.dml_table_expression_clause() is not{} table||table.tableview_name() is not{} name){throw Refuse("表の名前でない所への書き込みは、変換できません。",context);}
        Only(table,"書き込む表のこの形",[],PlSqlParser.RULE_tableview_name);
        Only(name,"書き込む表のこの名前",[PlSqlParser.PERIOD],PlSqlParser.RULE_identifier,PlSqlParser.RULE_id_expression);
        string[] parts=[Name(name.identifier()),..name.id_expression() is{} second?new[]{Name(second)}:[]];
        return new(parts.Length==2?parts[0]:null,parts[^1],context.table_alias() is{} alias?Name(alias):parts[^1]);
    }
    private static OracleInsert Insert(PlSqlParser.Insert_statementContext context){
        if(context.single_table_insert() is not{} insert||insert.error_logging_clause() is not null||insert.insert_into_clause().FIELDS() is not null){throw Refuse("この形の INSERT は、変換できません。",context);}
        var into=insert.insert_into_clause();
        var columns=into.paren_column_list() is{} list?Columns(list.column_list()):[];
        if(insert.select_statement() is{} select){return new(Written(into.general_table_ref()),columns,null,Whole(select),[]);}
        if(insert.values_clause().expressions_() is not [var values]){throw Refuse("この形の VALUES は、変換できません。",context);}
        return new(Written(into.general_table_ref()),columns,[..values.expression().Select(Expression)],null,Returned(insert.static_returning_clause()));
    }
    private static string[] Columns(PlSqlParser.Column_listContext context)=>[..context.column_name().Select(Last)];
    private static (OracleExpression Value,string[] Target)[] Returned(PlSqlParser.Static_returning_clauseContext? context){
        if(context is null){return [];}
        Only(context.into_clause(),"BULK COLLECT などの、INTO のこの形",[PlSqlParser.INTO,PlSqlParser.COMMA],PlSqlParser.RULE_general_element);
        var (values,targets)=(context.expressions_().expression(),context.into_clause().general_element());
        return values.Length==targets.Length?[..values.Zip(targets,static (value,target)=>(Expression(value),Target(target)))]:throw Refuse("RETURNING の値と変数の数が違います。",context);
    }
    private static OracleUpdate Update(PlSqlParser.Update_statementContext context){
        if(context.static_returning_clause() is not null){throw Refuse("UPDATE の RETURNING は、まだ変換できません。",context);}
        if(context.error_logging_clause() is not null||context.update_set_clause().VALUE() is not null){throw Refuse("この形の UPDATE は、変換できません。",context);}
        return new(Written(context.general_table_ref()),[..context.update_set_clause().column_based_update_set_clause().Select(static item=>
            item.column_name() is{} column?(Last(column),Expression(item.expression())):throw Refuse("(列, 列)=(SELECT …) の形は、まだ変換できません。",item))],Where(context.where_clause()));
    }
    private static OracleDelete Delete(PlSqlParser.Delete_statementContext context){
        if(context.static_returning_clause() is not null){throw Refuse("DELETE の RETURNING は、まだ変換できません。",context);}
        if(context.error_logging_clause() is not null){throw Refuse("この形の DELETE は、変換できません。",context);}
        return new(Written(context.general_table_ref()),Where(context.where_clause()));
    }
    private static OracleExpression? Where(PlSqlParser.Where_clauseContext? context)=>context is null?null:context.condition() is{} condition?Condition(condition):throw Refuse("カーソルの今の行(WHERE CURRENT OF)は、変換できません。",context);
    private static OracleTransaction Transaction(PlSqlParser.Transaction_control_statementsContext context){
        if(context.commit_statement() is{} commit){
            Only(commit,"COMMIT のこの形",[PlSqlParser.COMMIT,PlSqlParser.WORK]);
            return new("COMMIT");
        }
        if(context.rollback_statement() is{} rollback){
            Only(rollback,"ROLLBACK のこの形",[PlSqlParser.ROLLBACK,PlSqlParser.WORK,PlSqlParser.TO,PlSqlParser.SAVEPOINT],PlSqlParser.RULE_savepoint_name);
            return rollback.savepoint_name() is{} back?new("ROLLBACK TO",Name(back)):new("ROLLBACK");
        }
        return context.savepoint_statement() is{} point?new("SAVEPOINT",Name(point.savepoint_name())):throw Refuse("取引の決まりを変える文(SET TRANSACTION など)は、変換できません。",context);
    }

    // ---- 呼び出しとカーソル ----
    private static OracleCallStatement Called(PlSqlParser.Call_statementContext context){
        if(context.routine_name() is not [var name]||context.INTO() is not null||name.link_name() is not null||context.function_argument().Any(static list=>list.keep_clause() is not null)){throw Refuse("この呼び出しは、変換できません。",context);}
        return new([Name(name.identifier()),..name.id_expression().Select(Name)],[..context.function_argument().SelectMany(static list=>list.argument()).Select(static argument=>
            (argument.identifier() is{} written?Identifier(written):null,Expression(argument.expression())))]);
    }
    private static OraclePlStatement Moved(PlSqlParser.Cursor_manipulation_statementsContext context){
        if(context.open_statement() is{} open){
            var (name,arguments)=Opened(open.cursor_name(),open.expressions_());
            return new OracleOpen(name,arguments,null);
        }
        if(context.close_statement() is{} close){return new OracleClose(Named(close.cursor_name()));}
        if(context.open_for_statement() is{} variable){
            if(variable.select_statement() is not{} select||variable.using_clause() is not null){throw Refuse("文字から作った問い合わせを開く形は、変換できません。",context);}
            Only(variable.variable_name(),"このカーソルの変数",[PlSqlParser.PERIOD],PlSqlParser.RULE_id_expression);
            return new OracleOpen([..variable.variable_name().id_expression().Select(Name)],[],Whole(select));
        }
        var fetch=context.fetch_statement();
        if(fetch.BULK() is not null){throw Refuse("BULK COLLECT は、まだ変換できません。",context);}
        return new OracleFetchRow(Named(fetch.cursor_name()),[..fetch.variable_or_collection().Select(static target=>target.variable_name() is{} name&&name.id_expression() is{Length:>0} parts?parts.Select(Name).ToArray():throw Refuse("FETCH の INTO のこの形は、変換できません。",target))]);
    }
    // 並べ替えだけが付いた SELECT。
    private static OracleQuery Whole(PlSqlParser.Select_statementContext context){
        Only(context,"FOR UPDATE や行の数の制限など、SELECT のこの形",[],PlSqlParser.RULE_select_only_statement,PlSqlParser.RULE_order_by_clause);
        var query=Query(context.select_only_statement().subquery());
        return context.order_by_clause() switch{
            []=>query,
            [var order]=>query with{Ordered=true,Order=new(()=>Order(order))},
            _=>throw Refuse("ORDER BY が2つあります。",context)
        };
    }
    private static OracleOrder[] Order(PlSqlParser.Order_by_clauseContext context){
        if(context.SIBLINGS() is not null){throw Refuse("ORDER SIBLINGS BY は、変換できません。",context);}
        return [..context.order_by_elements().Select(static item=>new OracleOrder(Expression(item.expression()),item.DESC() is not null,item.NULLS() is null?null:item.FIRST() is not null))];
    }
    private static OracleFetch Fetch(PlSqlParser.Select_statementContext context){
        Only(context,"FOR UPDATE や行の数の制限など、SELECT のこの形",[],PlSqlParser.RULE_select_only_statement,PlSqlParser.RULE_order_by_clause);
        var subquery=context.select_only_statement().subquery();
        if(subquery.subquery_operation_part().Length!=0||subquery.with_clause() is not null||subquery.subquery_basic_elements().query_block() is not{} block){throw Refuse("UNION や WITH の結果を INTO で変数へ入れる形は、まだ変換できません。",context);}
        if(block.into_clause() is not{} into){throw Refuse("INTO の無い SELECT は、PL/SQL の文ではありません。",context);}
        Only(into,"BULK COLLECT などの、INTO のこの形",[PlSqlParser.INTO,PlSqlParser.COMMA],PlSqlParser.RULE_general_element);
        return new(Select(block,true),[..into.general_element().Select(Target)]);
    }
}
