using System.Globalization;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.SqlServer;

// 取り込み元の本文を保持せず、サポート対象の文・式・識別子・値だけを公開 C# に記録する。
public sealed partial record SqlServerTriggerProgram(TriggerActionType[] Events,bool NotForReplication,SqlServerTriggerProgram.Statement[] Body,bool DatabaseLevelEvents=false){
    public enum StatementKind{Block,Declare,SelectIntoVariables,If,RaiseError,Rollback,SetNoCount,SetVariable,Print,InsertValues,Return,TryCatch,Execute,InsertFromInserted,Update}
    public enum ExpressionKind{Integer,Text,Variable,Column,Compare,And,Or,Not,Between,NotBetween,IsNull,IsNotNull,
        Add,Convert,EventData,CurrentUser,GetDate,XmlValue,RowCount,TransactionCount,CountAll,ColumnUpdated,InSubquery,SelectValue,Sum,ScalarFunction,XmlExists}
    public enum SpecialType{Xml,SysName,NVarCharMax}
    public sealed record Expression(ExpressionKind Kind,string? Name=null,string? Qualifier=null,int Integer=0,bool Unicode=false,
        BooleanComparisonType Comparison=BooleanComparisonType.Equals,Expression[]? Operands=null,SpecialType? Type=null,
        string? Schema=null,Relation? Source=null,bool Distinct=false);
    public sealed record Variable(string Name,SqlDataTypeOption Type,SpecialType? Special=null);
    public sealed record Assignment(string Name,Expression Value,bool XmlModify=false);
    public sealed record Relation(string Name,string? Schema,string? Alias);
    public sealed record FromItem(Relation? Table=null,FromItem? Left=null,FromItem? Right=null,Expression? On=null);
    public sealed record Statement(StatementKind Kind,Statement[]? Steps=null,Variable[]? Variables=null,
        Assignment[]? Assignments=null,Relation[]? Relations=null,Expression? Predicate=null,Statement? Then=null,Statement? Else=null,
        Expression[]? Arguments=null,string[]? Columns=null,int? SourceLine=null,FromItem? From=null);

    /// <summary>DB トリガーで使う変数の型を宣言する。</summary>
    public static Variable Local(string name,SqlColumnStorage storage=SqlColumnStorage.Inferred,SpecialType? special=null)=>
        new(name,storage switch{
            SqlColumnStorage.Inferred when special.HasValue=>SqlDataTypeOption.None,
            SqlColumnStorage.TinyInt=>SqlDataTypeOption.TinyInt,SqlColumnStorage.SmallInt=>SqlDataTypeOption.SmallInt,
            SqlColumnStorage.Int=>SqlDataTypeOption.Int,SqlColumnStorage.BigInt=>SqlDataTypeOption.BigInt,
            SqlColumnStorage.Bit=>SqlDataTypeOption.Bit,SqlColumnStorage.DateTime=>SqlDataTypeOption.DateTime,
            _=>throw Unsupported()
        },special);

    /// <summary>SQL Server の構文ライブラリを参照せずに DB トリガーの式を宣言する。</summary>
    public static Expression Value(ExpressionKind kind,string? name=null,string? qualifier=null,int integer=0,bool unicode=false,
        SqlConstraintOperation comparison=SqlConstraintOperation.Equal,Expression[]? operands=null,SpecialType? type=null,
        string? schema=null,Relation? source=null,bool distinct=false)=>
        new(kind,name,qualifier,integer,unicode,comparison switch{
            SqlConstraintOperation.Equal=>BooleanComparisonType.Equals,
            SqlConstraintOperation.NotEqual=>BooleanComparisonType.NotEqualToBrackets,
            SqlConstraintOperation.Less=>BooleanComparisonType.LessThan,
            SqlConstraintOperation.LessOrEqual=>BooleanComparisonType.LessThanOrEqualTo,
            SqlConstraintOperation.Greater=>BooleanComparisonType.GreaterThan,
            SqlConstraintOperation.GreaterOrEqual=>BooleanComparisonType.GreaterThanOrEqualTo,
            _=>throw Unsupported()
        },operands,type,schema,source,distinct);

    internal static SqlServerTriggerProgram? Parse(string schema,string table,string name,bool insteadOf,string sql){
        using var reader=new StringReader(sql);
        var syntax=new TSql180Parser(true).Parse(reader,out var errors);
        if(errors.Count!=0||syntax is not TSqlScript{Batches:[{Statements:[TriggerStatementBody{
            Options.Count:0,WithAppend:false,MethodSpecifier:null,TriggerObject.Name:{} target,StatementList:{} block} trigger]}]}
            ||!Matches(trigger.Name,schema,name)||!Matches(target,schema,table)
            ||(insteadOf?trigger.TriggerType!=TriggerType.InsteadOf:trigger.TriggerType is not (TriggerType.For or TriggerType.After))
            ||trigger.TriggerActions.Count==0||trigger.TriggerActions.Any(static action=>action.TriggerActionType is not
                (TriggerActionType.Insert or TriggerActionType.Update or TriggerActionType.Delete))){
            return null;
        }
        try{
            var program=new SqlServerTriggerProgram(trigger.TriggerActions.Select(static action=>action.TriggerActionType).Order().ToArray(),
                trigger.IsNotForReplication,ReadBlock(block));
            _=program.ToSql(schema,table,name,insteadOf);
            return program;
        }catch(NotSupportedException){return null;}

        static bool Matches(SchemaObjectName identifier,string schemaName,string objectName)=>
            identifier.DatabaseIdentifier is null&&identifier.ServerIdentifier is null&&identifier.BaseIdentifier.Value==objectName
            &&(identifier.SchemaIdentifier is null||identifier.SchemaIdentifier.Value==schemaName);
    }

    internal static SqlServerTriggerProgram? ParseDatabase(string name,string sql,bool quotedIdentifier){
        using var reader=new StringReader(sql);
        var syntax=new TSql180Parser(quotedIdentifier).Parse(reader,out var errors);
        if(errors.Count!=0||syntax is not TSqlScript{Batches:[{Statements:[TriggerStatementBody{
            Options.Count:0,WithAppend:false,MethodSpecifier:null,IsNotForReplication:false,TriggerObject.TriggerScope:TriggerScope.Database,
            TriggerActions:[{TriggerActionType:TriggerActionType.Event,EventTypeGroup:EventGroupContainer{EventGroup:EventNotificationEventGroup.DdlDatabaseLevelEvents}}],
            TriggerType:TriggerType.For or TriggerType.After,Name.Identifiers:[var identifier],StatementList:{} block}]}]}
            ||identifier.Value!=name){return null;}
        try{
            var program=new SqlServerTriggerProgram([],false,ReadBlock(block),DatabaseLevelEvents:true);
            _=program.ToDatabaseSql(name);
            return program;
        }catch(NotSupportedException){return null;}
    }

    private static Statement[] ReadBlock(StatementList block){
        while(block.Statements is [BeginEndBlockStatement{StatementList:{} nested}]){block=nested;}
        return block.Statements.Select(ReadStatement).ToArray();
    }

    internal static Statement ReadStatement(TSqlStatement statement)=>ReadStatementCore(statement) with{SourceLine=statement.StartLine};

    private static Statement ReadStatementCore(TSqlStatement statement)=>statement switch{
        BeginEndBlockStatement block=>new(StatementKind.Block,Steps:block.StatementList.Statements.Select(ReadStatement).ToArray()),
        DeclareVariableStatement declaration=>new(StatementKind.Declare,Variables:declaration.Declarations.Select(ReadVariable).ToArray()),
        SelectStatement{Into:null,On:null,WithCtesAndXmlNamespaces:null,ComputeClauses.Count:0,OptimizerHints.Count:0,
            QueryExpression:QuerySpecification{FromClause:{} from,GroupByClause:null,HavingClause:null,TopRowFilter:null,
                OrderByClause:null,OffsetClause:null,ForClause:null,WindowClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified} select}
            =>new(StatementKind.SelectIntoVariables,Assignments:select.SelectElements.Select(static item=>
                item is SelectSetVariable{AssignmentKind:AssignmentKind.Equals} assignment
                    ?new Assignment(assignment.Variable.Name,Scalar(assignment.Expression)):throw Unsupported()).ToArray(),
                Relations:from.TableReferences.Select(static item=>item is NamedTableReference{TableHints.Count:0,TableSampleClause:null,
                    TemporalClause:null,SchemaObject:{DatabaseIdentifier:null,ServerIdentifier:null} relation} named
                    ?new Relation(relation.BaseIdentifier.Value,relation.SchemaIdentifier?.Value,named.Alias?.Value):throw Unsupported()).ToArray(),
                Predicate:select.WhereClause is{} where?Predicate(where.SearchCondition):null),
        IfStatement conditional=>new(StatementKind.If,Predicate:Predicate(conditional.Predicate),Then:ReadStatement(conditional.ThenStatement),
            Else:conditional.ElseStatement is{} alternative?ReadStatement(alternative):null),
        RaiseErrorStatement error when (int)error.RaiseErrorOptions==0=>new(StatementKind.RaiseError,Arguments:
            [Scalar(error.FirstParameter),Scalar(error.SecondParameter),Scalar(error.ThirdParameter),..error.OptionalParameters.Select(Scalar)]),
        RollbackTransactionStatement{ Name:null }=>new(StatementKind.Rollback),
        PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true}=>new(StatementKind.SetNoCount),
        SetVariableStatement{AssignmentKind:AssignmentKind.Equals,FunctionCallExists:false,CursorDefinition:null,Identifier:null,
            Variable:{} variable,Expression:{} value}=>new(StatementKind.SetVariable,Assignments:[new(variable.Name,Scalar(value))]),
        PrintStatement print=>new(StatementKind.Print,Arguments:[Scalar(print.Expression)]),
        ReturnStatement{Expression:null}=>new(StatementKind.Return),
        TryCatchStatement block=>new(StatementKind.TryCatch,Steps:block.TryStatements.Statements.Select(ReadStatement).ToArray(),
            Else:new(StatementKind.Block,Steps:block.CatchStatements.Statements.Select(ReadStatement).ToArray())),
        ExecuteStatement{Options.Count:0,ExecuteSpecification:{Variable:null,LinkedServer:null,ExecuteContext:null,
            ExecutableEntity:ExecutableProcedureReference{AdHocDataSource:null,Parameters.Count:0,
                ProcedureReference:{ProcedureVariable:null,ProcedureReference:{Number:null,Name.Identifiers:[var schema,var procedure]}}}}}
            =>new(StatementKind.Execute,Relations:[new(procedure.Value,schema.Value,null)]),
        InsertStatement{WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,InsertSpecification:{
            TopRowFilter:null,OutputClause:null,OutputIntoClause:null,
            Target:NamedTableReference{Alias:null,TableHints.Count:0,TableSampleClause:null,TemporalClause:null,
                SchemaObject:{DatabaseIdentifier:null,ServerIdentifier:null} relation},
            Columns:{Count:>0} columns,InsertSource:{} source}}
            =>ReadInsert(relation,columns,source),
        UpdateStatement{WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,UpdateSpecification:{TopRowFilter:null,
            OutputClause:null,OutputIntoClause:null,WhereClause:{Cursor:null,SearchCondition:{} condition},
            Target:NamedTableReference{Alias:null,TableHints.Count:0,TableSampleClause:null,TemporalClause:null,
                SchemaObject:{DatabaseIdentifier:null,ServerIdentifier:null} target},SetClauses:{Count:>0} sets} update}
            =>new(StatementKind.Update,Relations:[new(target.BaseIdentifier.Value,target.SchemaIdentifier?.Value,null)],
                Assignments:sets.Select(item=>ReadUpdateAssignment(target,item)).ToArray(),Predicate:Predicate(condition),From:ReadFrom(update.FromClause)),
        _=>throw Unsupported()
    };

    private static Assignment ReadUpdateAssignment(SchemaObjectName target,SetClause item){
        if(item is FunctionCallSetClause{MutatorFunction:{FunctionName.Value:var function,OverClause:null,WithinGroupClause:null,
            CallTarget:MultiPartIdentifierCallTarget{MultiPartIdentifier.Identifiers:[var xmlColumn]},
            Parameters:[StringLiteral query]}}&&function.Equals("modify",StringComparison.OrdinalIgnoreCase)){
            return new(xmlColumn.Value,Scalar(query),XmlModify:true);
        }
        if(item is not AssignmentSetClause{AssignmentKind:AssignmentKind.Equals,Variable:null,
            Column.MultiPartIdentifier.Identifiers:{} names,NewValue:{} value}){throw Unsupported();}
        var column=names switch{
            [var name]=>name,
            [var table,var name] when table.Value==target.BaseIdentifier.Value=>name,
            [var schema,var table,var name] when table.Value==target.BaseIdentifier.Value&&schema.Value==target.SchemaIdentifier?.Value=>name,
            _=>throw Unsupported()
        };
        return new(column.Value,Scalar(value));
    }

    private static Expression ReadSelectValue(ScalarSubquery subquery){
        if(subquery.QueryExpression is not QuerySpecification{GroupByClause:null,HavingClause:null,TopRowFilter:null,
            OrderByClause:null,OffsetClause:null,ForClause:null,WindowClause:null,
            UniqueRowFilter:UniqueRowFilter.NotSpecified or UniqueRowFilter.Distinct or UniqueRowFilter.All,
            SelectElements:[SelectScalarExpression{Expression:{} value,ColumnName:null}],
            FromClause.TableReferences:[NamedTableReference{TableHints.Count:0,TableSampleClause:null,TemporalClause:null,
                SchemaObject:{DatabaseIdentifier:null,ServerIdentifier:null} name} source]} select){throw Unsupported();}
        var relation=new Relation(name.BaseIdentifier.Value,name.SchemaIdentifier?.Value,source.Alias?.Value);
        return new(ExpressionKind.SelectValue,Operands:select.WhereClause is{} where?[Scalar(value),Predicate(where.SearchCondition)]:[Scalar(value)],
            Source:relation,Distinct:select.UniqueRowFilter==UniqueRowFilter.Distinct);
    }

    private static FromItem? ReadFrom(FromClause? from)=>from switch{
        null=>null,
        {TableReferences:[var table]}=>ReadFromItem(table),
        _=>throw Unsupported()
    };

    private static FromItem ReadFromItem(TableReference item)=>item switch{
        JoinParenthesisTableReference{Join:{} join}=>ReadFromItem(join),
        NamedTableReference{TableHints.Count:0,TableSampleClause:null,TemporalClause:null,
            SchemaObject:{DatabaseIdentifier:null,ServerIdentifier:null} name} named
            =>new(Table:new(name.BaseIdentifier.Value,name.SchemaIdentifier?.Value,named.Alias?.Value)),
        QualifiedJoin{QualifiedJoinType:QualifiedJoinType.Inner,JoinHint:JoinHint.None,SearchCondition:{} condition} join
            =>new(Left:ReadFromItem(join.FirstTableReference),Right:ReadFromItem(join.SecondTableReference),On:Predicate(condition)),
        _=>throw Unsupported()
    };
    private static Statement ReadInsert(SchemaObjectName target,IList<ColumnReferenceExpression> columns,InsertSource source){
        var relation=new Relation(target.BaseIdentifier.Value,target.SchemaIdentifier?.Value,null);
        var names=columns.Select(static column=>column.MultiPartIdentifier.Identifiers is [var identifier]
            ?identifier.Value:throw Unsupported()).ToArray();
        if(source is ValuesInsertSource{IsDefaultValues:false,RowValues:[var row]}){
            return new(StatementKind.InsertValues,Relations:[relation],Columns:names,Arguments:row.ColumnValues.Select(Scalar).ToArray());
        }
        if(source is SelectInsertSource{Select:QuerySpecification{FromClause:{} from,
                GroupByClause:null,HavingClause:null,TopRowFilter:null,OrderByClause:null,OffsetClause:null,ForClause:null,
                WindowClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified} select}){
            var sourceTable=ReadFrom(from);
            if(sourceTable is{Table:{Schema:null,Alias:null,Name:var name}}&&name.Equals("inserted",StringComparison.OrdinalIgnoreCase)){
                sourceTable=null;
            }
            return new(StatementKind.InsertFromInserted,Relations:[relation],Columns:names,
                Arguments:select.SelectElements.Select(static item=>item is SelectScalarExpression{Expression:{} value}
                    ?Scalar(value):throw Unsupported()).ToArray(),Predicate:select.WhereClause is{} where?Predicate(where.SearchCondition):null,
                From:sourceTable);
        }
        throw Unsupported();
    }

    private static Variable ReadVariable(DeclareVariableElement variable)=>variable switch{
        {Value:null,DataType:SqlDataTypeReference{Parameters.Count:0} type}=>new(variable.VariableName.Value,type.SqlDataTypeOption),
        {Value:null}=>new(variable.VariableName.Value,SqlDataTypeOption.None,ReadSpecialType(variable.DataType)),
        _=>throw Unsupported()
    };

    private static SpecialType ReadSpecialType(DataTypeReference type)=>type switch{
        XmlDataTypeReference{XmlSchemaCollection:null}=>SpecialType.Xml,
        UserDataTypeReference{Name.Identifiers:[var name]} when name.Value.Equals("sysname",StringComparison.OrdinalIgnoreCase)=>SpecialType.SysName,
        SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.NVarChar,Parameters:[MaxLiteral]}=>SpecialType.NVarCharMax,
        _=>throw Unsupported()
    };

    private static Expression Scalar(ScalarExpression expression)=>expression switch{
        ParenthesisExpression parentheses=>Scalar(parentheses.Expression),
        IntegerLiteral number when int.TryParse(number.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var value)
            =>new(ExpressionKind.Integer,Integer:value),
        StringLiteral text=>new(ExpressionKind.Text,Name:text.Value,Unicode:text.IsNational),
        VariableReference variable=>new(ExpressionKind.Variable,Name:variable.Name),
        ScalarSubquery query=>ReadSelectValue(query),
        GlobalVariableExpression{Name:var global} when global.Equals("@@ROWCOUNT",StringComparison.OrdinalIgnoreCase)=>new(ExpressionKind.RowCount),
        GlobalVariableExpression{Name:var global} when global.Equals("@@TRANCOUNT",StringComparison.OrdinalIgnoreCase)=>new(ExpressionKind.TransactionCount),
        ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var column]}=>new(ExpressionKind.Column,Name:column.Value),
        ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var source,var column]}
            =>new(ExpressionKind.Column,Name:column.Value,Qualifier:source.Value),
        ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var schema,var source,var column]}
            =>new(ExpressionKind.Column,Name:column.Value,Qualifier:source.Value,Schema:schema.Value),
        BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add} binary
            =>new(ExpressionKind.Add,Operands:[Scalar(binary.FirstExpression),Scalar(binary.SecondExpression)]),
        ConvertCall{Style:null} convert=>new(ExpressionKind.Convert,Operands:[Scalar(convert.Parameter)],Type:ReadSpecialType(convert.DataType)),
        ParameterlessCall{ParameterlessCallType:ParameterlessCallType.CurrentUser}=>new(ExpressionKind.CurrentUser),
        FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,Parameters.Count:0} function
            when function.FunctionName.Value.Equals("EVENTDATA",StringComparison.OrdinalIgnoreCase)=>new(ExpressionKind.EventData),
        FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,Parameters.Count:0} function
            when function.FunctionName.Value.Equals("GETDATE",StringComparison.OrdinalIgnoreCase)=>new(ExpressionKind.GetDate),
        FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,
            Parameters:[ColumnReferenceExpression{ColumnType:ColumnType.Wildcard,MultiPartIdentifier:null}]} function
            when function.FunctionName.Value.Equals("COUNT",StringComparison.OrdinalIgnoreCase)=>new(ExpressionKind.CountAll),
        FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,
            Parameters:[var value]} function when function.FunctionName.Value.Equals("SUM",StringComparison.OrdinalIgnoreCase)
            =>new(ExpressionKind.Sum,Operands:[Scalar(value)]),
        FunctionCall{CallTarget:MultiPartIdentifierCallTarget{MultiPartIdentifier.Identifiers:[var schema]},OverClause:null,
            WithinGroupClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,Parameters.Count:0} function
            =>new(ExpressionKind.ScalarFunction,Name:function.FunctionName.Value,Schema:schema.Value),
        FunctionCall{CallTarget:MultiPartIdentifierCallTarget{MultiPartIdentifier.Identifiers:[var source,var column]},
            OverClause:null,WithinGroupClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,Parameters:[StringLiteral query]} function
            when function.FunctionName.Value.Equals("exist",StringComparison.OrdinalIgnoreCase)
            =>new(ExpressionKind.XmlExists,Operands:[new(ExpressionKind.Column,Name:column.Value,Qualifier:source.Value),Scalar(query)]),
        FunctionCall{CallTarget:ExpressionCallTarget{Expression:VariableReference variable},OverClause:null,WithinGroupClause:null,
            Parameters:[StringLiteral path,StringLiteral type]} function when function.FunctionName.Value.Equals("value",StringComparison.OrdinalIgnoreCase)
            =>new(ExpressionKind.XmlValue,Operands:[Scalar(variable),Scalar(path)],Type:type.Value.ToLowerInvariant() switch{
                "sysname"=>SpecialType.SysName,"nvarchar(max)"=>SpecialType.NVarCharMax,_=>throw Unsupported()}),
        _=>throw Unsupported()
    };

    private static Expression Predicate(BooleanExpression expression)=>expression switch{
        BooleanParenthesisExpression parentheses=>Predicate(parentheses.Expression),
        UpdateCall{Identifier:{} column}=>new(ExpressionKind.ColumnUpdated,Name:column.Value),
        InPredicate{NotDefined:false,Values.Count:0,Expression:{} value,Subquery:{} query}
            =>new(ExpressionKind.InSubquery,Operands:[Scalar(value),ReadSelectValue(query)]),
        BooleanBinaryExpression binary=>new(binary.BinaryExpressionType==BooleanBinaryExpressionType.And?ExpressionKind.And:ExpressionKind.Or,
            Operands:[Predicate(binary.FirstExpression),Predicate(binary.SecondExpression)]),
        BooleanComparisonExpression comparison=>new(ExpressionKind.Compare,Comparison:comparison.ComparisonType==BooleanComparisonType.NotEqualToExclamation
            ?BooleanComparisonType.NotEqualToBrackets:comparison.ComparisonType,
            Operands:[Scalar(comparison.FirstExpression),Scalar(comparison.SecondExpression)]),
        BooleanNotExpression not=>new(ExpressionKind.Not,Operands:[Predicate(not.Expression)]),
        BooleanTernaryExpression between=>new(between.TernaryExpressionType==BooleanTernaryExpressionType.Between?ExpressionKind.Between:ExpressionKind.NotBetween,
            Operands:[Scalar(between.FirstExpression),Scalar(between.SecondExpression),Scalar(between.ThirdExpression)]),
        BooleanIsNullExpression isNull=>new(isNull.IsNot?ExpressionKind.IsNotNull:ExpressionKind.IsNull,Operands:[Scalar(isNull.Expression)]),
        _=>throw Unsupported()
    };

    internal string ToSql(string schema,string table,string name,bool insteadOf){
        if(this.DatabaseLevelEvents||this.Events.Length==0||this.Body.Length==0){throw Unsupported();}
        var events=string.Join(",",this.Events.Select(static action=>action switch{
            TriggerActionType.Insert=>"INSERT",TriggerActionType.Update=>"UPDATE",TriggerActionType.Delete=>"DELETE",_=>throw Unsupported()
        }));
        var replication=this.NotForReplication?" NOT FOR REPLICATION":"";
        return this.WriteSql($"CREATE TRIGGER {Qualified(schema,name)} ON {Qualified(schema,table)} {(insteadOf?"INSTEAD OF":"AFTER")} {events}{replication} AS");
    }
    internal string ToDatabaseSql(string name){
        if(!this.DatabaseLevelEvents||this.Events.Length!=0||this.NotForReplication||this.Body.Length==0){throw Unsupported();}
        return this.WriteSql($"CREATE TRIGGER {Quote(name)} ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS AS");
    }

    internal IEnumerable<(string Schema,string Name)> CalledProcedures()=>this.Body.SelectMany(Statements)
        .Where(static statement=>statement is{Kind:StatementKind.Execute,Relations:[{Schema:not null,Alias:null}]})
        .Select(static statement=>(statement.Relations![0].Schema!,statement.Relations[0].Name));

    internal IEnumerable<(string Schema,string Name)> CalledFunctions()=>this.Body.SelectMany(Statements).SelectMany(Expressions)
        .Where(static expression=>expression is{Kind:ExpressionKind.ScalarFunction,Schema:not null,Name:not null})
        .Select(static expression=>(expression.Schema!,expression.Name!));

    private static IEnumerable<Statement> Statements(Statement statement){
        yield return statement;
        foreach(var child in statement.Steps??[]){foreach(var nested in Statements(child)){yield return nested;}}
        if(statement.Then is{} then){foreach(var nested in Statements(then)){yield return nested;}}
        if(statement.Else is{} alternative){foreach(var nested in Statements(alternative)){yield return nested;}}
    }

    private static IEnumerable<Expression> Expressions(Statement statement){
        foreach(var expression in (statement.Arguments??[]).Concat((statement.Assignments??[]).Select(static assignment=>assignment.Value))){
            foreach(var nested in Expressions(expression)){yield return nested;}
        }
        if(statement.Predicate is{} predicate){foreach(var nested in Expressions(predicate)){yield return nested;}}
        if(statement.From is{} from){foreach(var nested in JoinExpressions(from)){yield return nested;}}
    }

    private static IEnumerable<Expression> JoinExpressions(FromItem from){
        if(from.On is{} on){foreach(var nested in Expressions(on)){yield return nested;}}
        if(from.Left is{} left){foreach(var nested in JoinExpressions(left)){yield return nested;}}
        if(from.Right is{} right){foreach(var nested in JoinExpressions(right)){yield return nested;}}
    }

    private static IEnumerable<Expression> Expressions(Expression expression){
        yield return expression;
        foreach(var child in expression.Operands??[]){foreach(var nested in Expressions(child)){yield return nested;}}
    }

    private string WriteSql(string header){
        var sql=new StringBuilder(header);
        var line=1;
        Append("BEGIN");
        foreach(var statement in this.Body){WriteStatement(statement);}
        Append("END");
        return sql.ToString();

        // 構造の区切りを同じ行に置けるようにして、ERROR_LINE() が返す各文の行を保持する。
        void Append(string text,int? sourceLine=null){
            if(sourceLine is <1 or >100000){throw Unsupported();}
            if(sourceLine is{} target&&target>line){
                sql.Append('\n',target-line);
                line=target;
            }else{
                sql.Append(' ');
            }
            sql.Append(text);
            line+=text.Count(static character=>character=='\n');
        }

        void WriteBlock(Statement[] steps){
            foreach(var child in steps){WriteStatement(child);}
            Append("END");
        }

        void WriteStatement(Statement statement){
            var sourceLine=statement.SourceLine??line+1;
            switch(statement){
                case {Kind:StatementKind.Block,Steps:{Length:>0} steps}:
                    Append("BEGIN",sourceLine);
                    WriteBlock(steps);
                    break;
                case {Kind:StatementKind.If,Predicate:{} predicate,Then:{} then}:
                    Append("IF "+Sql(predicate),sourceLine);
                    if(statement.Else is not null&&AcceptsElse(then)){
                        Append("BEGIN");
                        WriteStatement(then);
                        Append("END");
                    }else{
                        WriteStatement(then);
                    }
                    if(statement.Else is{} alternative){
                        Append("ELSE");
                        WriteStatement(alternative);
                    }
                    break;
                case {Kind:StatementKind.TryCatch,Steps:{Length:>0} body,Else:{Kind:StatementKind.Block,Steps:{Length:>0} handler}}:
                    Append("BEGIN TRY",sourceLine);
                    foreach(var child in body){WriteStatement(child);}
                    Append("END TRY BEGIN CATCH");
                    foreach(var child in handler){WriteStatement(child);}
                    Append("END CATCH;");
                    break;
                default:
                    Append(Sql(statement),sourceLine);
                    break;
            }
        }

        static bool AcceptsElse(Statement statement)=>statement.Kind==StatementKind.If
            &&(statement.Else is null||AcceptsElse(statement.Else));
    }

    private static string Sql(Statement statement)=>statement switch{
        {Kind:StatementKind.Declare,Variables:{Length:>0} variables}=>"DECLARE "+string.Join(",",variables.Select(static variable=>
            VariableName(variable.Name)+" "+(variable.Special is{} special?TypeSql(special):VariableType(variable.Type))))+";",
        {Kind:StatementKind.SelectIntoVariables,Assignments:{Length:>0} assignments,Relations:{Length:>0} relations}
            =>"SELECT "+string.Join(",",assignments.Select(static assignment=>VariableName(assignment.Name)+"="+Sql(assignment.Value)))+
                " FROM "+string.Join(",",relations.Select(static relation=>Qualified(relation.Schema,relation.Name)
                    +(relation.Alias is null?"":" AS "+Quote(relation.Alias))))+(statement.Predicate is{} predicate?" WHERE "+Sql(predicate):"")+";",
        {Kind:StatementKind.RaiseError,Arguments:[{Kind:ExpressionKind.Text or ExpressionKind.Integer}, {Kind:ExpressionKind.Integer},
            {Kind:ExpressionKind.Integer},..]}=>"RAISERROR ("+string.Join(",",statement.Arguments.Select(Sql))+");",
        {Kind:StatementKind.Rollback}=>"ROLLBACK TRANSACTION;",
        {Kind:StatementKind.SetNoCount}=>"SET NOCOUNT ON;",
        {Kind:StatementKind.SetVariable,Assignments:[var assignment]}=>"SET "+VariableName(assignment.Name)+"="+Sql(assignment.Value)+";",
        {Kind:StatementKind.Print,Arguments:[var value]}=>"PRINT "+Sql(value)+";",
        {Kind:StatementKind.Return}=>"RETURN;",
        {Kind:StatementKind.Execute,Relations:[{Schema:{} schema,Name:var procedure,Alias:null}]}=>"EXECUTE "+Qualified(schema,procedure)+";",
        {Kind:StatementKind.InsertValues,Relations:[{Alias:null} relation],Columns:{Length:>0} columns,Arguments:{} values}
            when columns.Length==values.Length=>"INSERT INTO "+Qualified(relation.Schema,relation.Name)+" ("+string.Join(",",columns.Select(Quote))+
                ") VALUES ("+string.Join(",",values.Select(Sql))+");",
        {Kind:StatementKind.InsertFromInserted,Relations:[{Alias:null} relation],Columns:{Length:>0} columns,Arguments:{} values}
            when columns.Length==values.Length=>"INSERT INTO "+Qualified(relation.Schema,relation.Name)+" ("+string.Join(",",columns.Select(Quote))+
                ") SELECT "+string.Join(",",values.Select(Sql))+" FROM "+(statement.From is{} from?Sql(from):"inserted")
                +(statement.Predicate is{} predicate?" WHERE "+Sql(predicate):"")+";",
        {Kind:StatementKind.Update,Relations:[{Alias:null} relation],Assignments:{Length:>0} assignments,Predicate:{} condition}
            =>"UPDATE "+Qualified(relation.Schema,relation.Name)+" SET "+string.Join(",",assignments.Select(SqlUpdateAssignment))
                +(statement.From is{} from?" FROM "+Sql(from):"")+" WHERE "+Sql(condition)+";",
        _=>throw Unsupported()
    };

    internal static string Sql(Expression expression)=>expression switch{
        {Kind:ExpressionKind.Integer}=>expression.Integer.ToString(CultureInfo.InvariantCulture),
        {Kind:ExpressionKind.Text,Name:{} text}=>(expression.Unicode?"N'":"'")+text.Replace("'","''",StringComparison.Ordinal)+"'",
        {Kind:ExpressionKind.Variable,Name:{} name}=>VariableName(name),
        {Kind:ExpressionKind.Column,Name:{} name} when expression.Schema is null=>Qualified(expression.Qualifier,name),
        {Kind:ExpressionKind.Column,Name:{} name,Schema:{} schema,Qualifier:{} qualifier}=>Quote(schema)+"."+Qualified(qualifier,name),
        {Kind:ExpressionKind.Compare,Operands:[var left,var right]}=>"("+Sql(left)+Comparison(expression.Comparison)+Sql(right)+")",
        {Kind:ExpressionKind.And or ExpressionKind.Or,Operands:[var left,var right]}
            =>"("+Sql(left)+(expression.Kind==ExpressionKind.And?" AND ":" OR ")+Sql(right)+")",
        {Kind:ExpressionKind.Not,Operands:[var value]}=>"(NOT "+Sql(value)+")",
        {Kind:ExpressionKind.Between or ExpressionKind.NotBetween,Operands:[var value,var min,var max]}
            =>"("+Sql(value)+(expression.Kind==ExpressionKind.Between?" BETWEEN ":" NOT BETWEEN ")+Sql(min)+" AND "+Sql(max)+")",
        {Kind:ExpressionKind.IsNull or ExpressionKind.IsNotNull,Operands:[var value]}
            =>"("+Sql(value)+(expression.Kind==ExpressionKind.IsNull?" IS NULL)":" IS NOT NULL)"),
        {Kind:ExpressionKind.Add,Operands:[var left,var right]}=>"("+Sql(left)+"+"+Sql(right)+")",
        {Kind:ExpressionKind.Convert,Type:{} type,Operands:[var value]}=>"CONVERT("+TypeSql(type)+","+Sql(value)+")",
        {Kind:ExpressionKind.EventData}=>"EVENTDATA()",
        {Kind:ExpressionKind.CurrentUser}=>"CURRENT_USER",
        {Kind:ExpressionKind.GetDate}=>"GETDATE()",
        {Kind:ExpressionKind.RowCount}=>"@@ROWCOUNT",
        {Kind:ExpressionKind.TransactionCount}=>"@@TRANCOUNT",
        {Kind:ExpressionKind.CountAll}=>"COUNT(*)",
        {Kind:ExpressionKind.Sum,Operands:[var value]}=>"SUM("+Sql(value)+")",
        {Kind:ExpressionKind.ScalarFunction,Schema:{} schema,Name:{} name}=>Qualified(schema,name)+"()",
        {Kind:ExpressionKind.XmlExists,Operands:[{Kind:ExpressionKind.Column} column,{Kind:ExpressionKind.Text} query]}
            =>Sql(column)+".exist("+Sql(query)+")",
        {Kind:ExpressionKind.ColumnUpdated,Name:{} column}=>"UPDATE("+Quote(column)+")",
        {Kind:ExpressionKind.InSubquery,Operands:[var value,{Kind:ExpressionKind.SelectValue} query]}=>"("+Sql(value)+" IN "+Sql(query)+")",
        {Kind:ExpressionKind.SelectValue,Source:{} source,Operands:[var value,..] items} when items.Length<=2
            =>"(SELECT "+(expression.Distinct?"DISTINCT ":"")+Sql(value)+" FROM "+Qualified(source.Schema,source.Name)
                +(source.Alias is null?"":" AS "+Quote(source.Alias))+(items.Length==2?" WHERE "+Sql(items[1]):"")+")",
        {Kind:ExpressionKind.XmlValue,Type:{} type,Operands:[{Kind:ExpressionKind.Variable} source,{Kind:ExpressionKind.Text} path]}
            =>Sql(source)+".value("+Sql(path)+",'"+TypeSql(type)+"')",
        _=>throw Unsupported()
    };

    private static string SqlUpdateAssignment(Assignment assignment)=>assignment switch{
        {XmlModify:false}=>Quote(assignment.Name)+"="+Sql(assignment.Value),
        {XmlModify:true,Value.Kind:ExpressionKind.Text}=>Quote(assignment.Name)+".modify("+Sql(assignment.Value)+")",
        _=>throw Unsupported()
    };

    internal static string Sql(FromItem from)=>from switch{
        {Table:{} table,Left:null,Right:null,On:null}=>Qualified(table.Schema,table.Name)+(table.Alias is null?"":" AS "+Quote(table.Alias)),
        {Table:null,Left:{} left,Right:{} right,On:{} condition}=>Sql(left)+" INNER JOIN "+Sql(right)+" ON "+Sql(condition),
        _=>throw Unsupported()
    };

    private static string Comparison(BooleanComparisonType comparison)=>comparison switch{
        BooleanComparisonType.Equals=>"=",
        BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>"<>",
        BooleanComparisonType.LessThan=>"<",BooleanComparisonType.LessThanOrEqualTo=>"<=",
        BooleanComparisonType.GreaterThan=>">",BooleanComparisonType.GreaterThanOrEqualTo=>">=",
        _=>throw Unsupported()
    };
    private static string VariableType(SqlDataTypeOption type)=>type switch{
        SqlDataTypeOption.TinyInt=>"tinyint",SqlDataTypeOption.SmallInt=>"smallint",
        SqlDataTypeOption.Int=>"int",SqlDataTypeOption.BigInt=>"bigint",SqlDataTypeOption.Bit=>"bit",
        SqlDataTypeOption.DateTime=>"datetime",
        _=>throw Unsupported()
    };
    private static string TypeSql(SpecialType type)=>type switch{
        SpecialType.Xml=>"xml",SpecialType.SysName=>"sysname",SpecialType.NVarCharMax=>"nvarchar(max)",_=>throw Unsupported()
    };
    private static string VariableName(string name)=>name.Length is >1 and <=128&&name[0]=='@'&&(char.IsLetter(name[1])||name[1]=='_')
        &&name.Skip(2).All(static character=>char.IsLetterOrDigit(character)||character=='_')?name:throw Unsupported();
    private static string Quote(string name)=>name.Length is >0 and <=128?SqlServerSchemaScript.Quote(name):throw Unsupported();
    private static string Qualified(string? schema,string name)=>schema is null?Quote(name):Quote(schema)+"."+Quote(name);
    private static NotSupportedException Unsupported()=>new("トリガーの文・式またはオプションを型付き定義で復元できません。");
}
