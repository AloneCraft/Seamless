using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

// 履歴の候補をカーソルで読み、一時表へ各時点の値を記録して有効終了日時を更新する手続き。
// 任意の SQL 本文を保持せず、名前と型付きの値だけから再生成できる形を受け付ける。
internal sealed record SqlServerTemporalChangeProgram(
    string SourceSchema,string CurrentTable,string HistoryTable,string Key,string Value,string Start,string? End,
    string TempTable,string[] ResultColumns,int ValueLength,string Index,string Cursor,
    string LastCutoff,string NewCutoff,string EndVariable,string KeyVariable,string StartVariable,DateTime EndTime,
    string HistoryAlias,string CurrentAlias,string AsOfAlias,string UpdateAlias,string NextAlias){

    internal enum ExtraColumnKind{Text,Bit,Binary,Integer,Decimal,BigInteger,Geography}
    internal sealed record ExtraColumn(string Source,ExtraColumnKind Kind,int Length=0,string? Alias=null,int Scale=0,bool CoalesceZero=false);
    internal sealed record TemporalJoin(string Schema,string Table,string Alias,bool LeftOuter,string LeftAlias,string LeftColumn,string RightColumn);
    internal sealed record NullReplacement(int Ordinal,string Value,bool Unicode);
    internal sealed record RelatedCursor(string Name,string KeyVariable,string Schema,string CurrentTable,string HistoryTable,
        string HistoryAlias,string CurrentAlias,string Key,string Start,string MatchAlias,string MatchColumn,bool SkipInitialDate);
    internal sealed record InitialDate(string Variable,DateOnly Value);
    [global::System.Text.Json.Serialization.JsonInclude]
    internal ExtraColumn[]? ExtraColumns{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal string? NonzeroColumn{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal TemporalJoin[]? Joins{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal NullReplacement[]? NullReplacements{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal RelatedCursor[]? RelatedCursors{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal InitialDate? ExcludedInitialDate{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal bool CursorEventTime{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal bool ExplicitNullableEnd{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal Dictionary<int,string>? OutputAliases{get;init;}

    internal static SqlServerTemporalChangeProgram? Read(ProcedureStatementBody procedure,RoutineCatalog routine,Action<string>? report=null){
        if(routine.OwnerName!="dbo"||procedure.Parameters is not [var last,var next]||
            procedure.StatementList.Statements is not [BeginEndBlockStatement outer]||
            outer.StatementList.Statements.ToArray() is not [PredicateSetStatement,PredicateSetStatement,DeclareVariableStatement{Declarations:[var end]},..var statements]){
            return null;
        }
        InitialDate? initialDate=null;
        if(statements is [DeclareVariableStatement{Declarations:[{DataType:SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Date},
            VariableName:{} initialName,Value:StringLiteral initialValue}]},..var afterDate]
            &&DateOnly.TryParseExact(initialValue.Value,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)){
            initialDate=new(initialName.Value,date);
            statements=afterDate;
        }
        if(statements is not [CreateTableStatement temp,..var body]){return null;}
        const int cursorStatements=6;
        const int primaryAndResultStatements=13;
        var extraStatements=body.Length-primaryAndResultStatements;
        if(extraStatements<0||extraStatements%(cursorStatements+1)!=0){return null;}
        var extraCursors=extraStatements/(cursorStatements+1);
        var related=new List<RelatedCursor>();
        for(var i=0;i<extraCursors;i++){
            if(body[i] is not DeclareVariableStatement{Declarations:[var relatedKey]}||
                ReadRelated(body.AsSpan(extraCursors+2+i*cursorStatements,cursorStatements),relatedKey.VariableName.Value,initialDate) is not{} item){
                return null;
            }
            related.Add(item);
        }
        if(body.Take(extraCursors+2).Skip(extraCursors).ToArray() is not
                [DeclareVariableStatement{Declarations:[var key]},DeclareVariableStatement{Declarations:[var start]}]||
            body[(extraCursors+2+extraCursors*cursorStatements)..] is not [
                DeclareCursorStatement{CursorDefinition.Select.QueryExpression:BinaryQueryExpression{
                    FirstQueryExpression:QuerySpecification{FromClause.TableReferences:[NamedTableReference history]} historySelect,
                    SecondQueryExpression:QuerySpecification{FromClause.TableReferences:[NamedTableReference current],SelectElements:[_,var candidateStart]}
                }} cursor,OpenCursorStatement,FetchCursorStatement,
                WhileStatement{Statement:BeginEndBlockStatement{StatementList.Statements:
                    [InsertStatement{InsertSpecification.InsertSource:SelectInsertSource{Select:QuerySpecification{
                        FromClause.TableReferences:[var temporalSource],
                        SelectElements:[var id,var value,..,var validFrom,var validTo]
                    } insertion}},FetchCursorStatement]}},CloseCursorStatement,DeallocateCursorStatement,
                CreateIndexStatement index,UpdateStatement{UpdateSpecification.FromClause.TableReferences:[NamedTableReference{Alias:{} updateAlias}]} update,
                SelectStatement{QueryExpression:QuerySpecification output},DropTableStatement,ReturnStatement]||
            temp.Definition.ColumnDefinitions is not [_,var text,..,_,_]||
            text.DataType is not SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.NVarChar,Parameters:[IntegerLiteral width]}||
            !int.TryParse(width.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var length)||length is <1 or >4000||
            end.Value is not StringLiteral literal||!DateTime.TryParseExact(literal.Value,"yyyyMMdd HH:mm:ss.fffffff",
                CultureInfo.InvariantCulture,DateTimeStyles.None,out var endTime)||
            current.SchemaObject.SchemaIdentifier is not{} schema||history.Alias is null||current.Alias is null||
            ColumnName(id) is not{} idName||ColumnName(value) is not{} valueName||ColumnName(candidateStart) is not{} candidateStartName){
            report?.Invoke("カーソル・一時表・時点参照の構造が一致しません。");
            return null;
        }
        var cursorEventTime=validFrom is SelectScalarExpression{Expression:VariableReference time}&&time.Name==start.VariableName.Value
            &&validTo is SelectScalarExpression{Expression:NullLiteral};
        var startName=cursorEventTime?candidateStartName:ColumnName(validFrom);
        var endName=cursorEventTime?null:ColumnName(validTo);
        if(startName is null||!cursorEventTime&&endName is null){return null;}
        var joins=new List<TemporalJoin>();
        if(ReadSource(temporalSource,joins)?.Alias is not{} asOfAlias){return null;}
        var projection=insertion.SelectElements;
        var columns=temp.Definition.ColumnDefinitions;
        if(columns.Count!=projection.Count){return null;}
        var extra=new List<ExtraColumn>();
        for(var i=2;i<columns.Count-2;i++){
            if(projection[i] is not SelectScalarExpression projected){return null;}
            var expression=projected.Expression;
            var coalesce=expression is CoalesceExpression{Expressions:[ColumnReferenceExpression,IntegerLiteral{Value:"0"}]};
            if(coalesce){expression=((CoalesceExpression)expression).Expressions[0];}
            if(expression is not ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var qualifier,var source]}){return null;}
            var name=source.Value;
            var item=columns[i].DataType switch{
                SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.NVarChar,Parameters:[IntegerLiteral textWidth]}
                    when int.TryParse(textWidth.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var maximum)&&maximum is >=1 and <=4000
                    =>new ExtraColumn(name,ExtraColumnKind.Text,maximum),
                SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Bit,Parameters.Count:0}=>new ExtraColumn(name,ExtraColumnKind.Bit),
                SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.VarBinary,Parameters:[MaxLiteral]}=>new ExtraColumn(name,ExtraColumnKind.Binary),
                SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Int,Parameters.Count:0}=>new ExtraColumn(name,ExtraColumnKind.Integer),
                SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.BigInt,Parameters.Count:0}=>new ExtraColumn(name,ExtraColumnKind.BigInteger),
                UserDataTypeReference{Name.Identifiers:[{Value:"geography"}],Parameters.Count:0}=>new ExtraColumn(name,ExtraColumnKind.Geography),
                SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Decimal,Parameters:[IntegerLiteral precision,IntegerLiteral scale]}
                    when int.TryParse(precision.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var p)&&p is >=1 and <=38
                    &&int.TryParse(scale.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var s)&&s>=0&&s<=p
                    =>new ExtraColumn(name,ExtraColumnKind.Decimal,p,Scale:s),
                _=>null
            };
            if(item is null){return null;}
            extra.Add(item with{Alias=qualifier.Value==asOfAlias.Value?null:qualifier.Value,CoalesceZero=coalesce});
        }
        var replacements=new List<NullReplacement>();
        var outputAliases=new Dictionary<int,string>();
        for(var i=0;i<output.SelectElements.Count;i++){
            if(output.SelectElements[i] is SelectScalarExpression{Expression:FunctionCall{
                FunctionName.Value:var function,Parameters:[ColumnReferenceExpression,StringLiteral substitute]}}
                &&function.Equals("ISNULL",StringComparison.OrdinalIgnoreCase)){
                replacements.Add(new(i,substitute.Value,substitute.IsNational));
            }else if(output.SelectElements[i] is SelectScalarExpression{Expression:ColumnReferenceExpression,ColumnName.Identifier:{} alias}){
                outputAliases.Add(i,alias.Value);
            }
        }
        var filter=historySelect.WhereClause?.SearchCondition is BooleanBinaryExpression{SecondExpression:BooleanComparisonExpression{
            ComparisonType:BooleanComparisonType.NotEqualToBrackets,
            FirstExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[_,var flag]},SecondExpression:IntegerLiteral{Value:"0"}
        }}?flag.Value:null;
        var aliases=new TablesInUpdate();
        update.Accept(aliases);
        if(aliases.Names.Count!=2||aliases.Names.Where(name=>name!=updateAlias.Value).ToArray() is not [var nextAlias]){
            report?.Invoke("相関更新の別名が一致しません: "+string.Join(",",aliases.Names));
            return null;
        }
        var program=new SqlServerTemporalChangeProgram(schema.Value,current.SchemaObject.BaseIdentifier.Value,history.SchemaObject.BaseIdentifier.Value,
            idName,valueName,startName,endName,temp.SchemaObjectName.BaseIdentifier.Value,
            columns.Select(static column=>column.ColumnIdentifier.Value).ToArray(),
            length,index.Name.Value,cursor.Name.Value,last.VariableName.Value,next.VariableName.Value,end.VariableName.Value,
            key.VariableName.Value,start.VariableName.Value,endTime,history.Alias.Value,current.Alias.Value,asOfAlias.Value,updateAlias.Value,nextAlias){
                ExtraColumns=extra.Count==0?null:extra.ToArray(),NonzeroColumn=filter,
                Joins=joins.Count==0?null:joins.ToArray(),NullReplacements=replacements.Count==0?null:replacements.ToArray(),
                RelatedCursors=related.Count==0?null:related.ToArray(),ExcludedInitialDate=initialDate,CursorEventTime=cursorEventTime,
                ExplicitNullableEnd=columns[^1].Constraints is [NullableConstraintDefinition{Nullable:true}],
                OutputAliases=outputAliases.Count==0?null:outputAliases
            };
        string sql;
        try{sql=program.ToSql(routine.SchemaName,routine.Name);}
        catch(NotSupportedException error){report?.Invoke(error.Message);return null;}
        using var reader=new StringReader(sql);
        var parse=new TSql170Parser(true);
        var generated=parse.Parse(reader,out var errors);
        if(errors.Count==0&&generated is TSqlScript{Batches:[{Statements:[ProcedureStatementBody roundTrip]}]}){
            return SameDefinition(procedure,roundTrip,report)?program:null;
        }
        report?.Invoke("再生成した定義を解析できません: "+string.Join(",",errors.Select(static error=>error.Message)));
        return null;
    }

    private static string? ColumnName(SelectElement element)=>
        element is SelectScalarExpression{Expression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[_,var column]}}?column.Value:null;

    private static RelatedCursor? ReadRelated(ReadOnlySpan<TSqlStatement> statements,string keyVariable,InitialDate? date){
        if(statements is not [DeclareCursorStatement{CursorDefinition.Select.QueryExpression:BinaryQueryExpression{
                FirstQueryExpression:QuerySpecification{FromClause.TableReferences:[NamedTableReference{Alias:{} historyAlias} history],
                    SelectElements:[var key,var from]} historySelect,
                SecondQueryExpression:QuerySpecification{FromClause.TableReferences:[NamedTableReference{Alias:{} currentAlias,
                    SchemaObject.SchemaIdentifier:{} schema} current]}
            }} cursor,OpenCursorStatement,FetchCursorStatement,WhileStatement{Statement:BeginEndBlockStatement{StatementList.Statements:[
                InsertStatement{InsertSpecification.InsertSource:SelectInsertSource{Select:QuerySpecification{
                    WhereClause.SearchCondition:BooleanComparisonExpression{FirstExpression:ColumnReferenceExpression{
                        MultiPartIdentifier.Identifiers:[var matchAlias,var matchColumn]}}
                }}},FetchCursorStatement]}},CloseCursorStatement,DeallocateCursorStatement]
            ||ColumnName(key) is not{} keyColumn||ColumnName(from) is not{} startColumn){
            return null;
        }
        var skip=historySelect.WhereClause?.SearchCondition is BooleanBinaryExpression{
            SecondExpression:BooleanComparisonExpression{ComparisonType:BooleanComparisonType.NotEqualToBrackets,SecondExpression:VariableReference variable}
        }&&variable.Name==date?.Variable;
        return new(cursor.Name.Value,keyVariable,schema.Value,current.SchemaObject.BaseIdentifier.Value,history.SchemaObject.BaseIdentifier.Value,
            historyAlias.Value,currentAlias.Value,keyColumn,startColumn,matchAlias.Value,matchColumn.Value,skip);
    }

    private static NamedTableReference? ReadSource(TableReference reference,List<TemporalJoin> joins){
        if(reference is NamedTableReference table){return table;}
        if(reference is not QualifiedJoin{QualifiedJoinType:QualifiedJoinType.Inner or QualifiedJoinType.LeftOuter,
            SecondTableReference:NamedTableReference{SchemaObject.SchemaIdentifier:{} schema,Alias:{} alias} right,
            SearchCondition:BooleanComparisonExpression{ComparisonType:BooleanComparisonType.Equals,
                FirstExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var leftAlias,var leftColumn]},
                SecondExpression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var rightAlias,var rightColumn]}}} join
            ||rightAlias.Value!=alias.Value||ReadSource(join.FirstTableReference,joins) is not{} root){
            return null;
        }
        joins.Add(new(schema.Value,right.SchemaObject.BaseIdentifier.Value,alias.Value,join.QualifiedJoinType==QualifiedJoinType.LeftOuter,
            leftAlias.Value,leftColumn.Value,rightColumn.Value));
        return root;
    }

    private sealed class TablesInUpdate:TSqlFragmentVisitor{
        internal List<string> Names{get;}=[];
        public override void ExplicitVisit(NamedTableReference node){
            if(node.Alias is{} alias){this.Names.Add(alias.Value);}
            base.ExplicitVisit(node);
        }
    }

    internal static bool SameDefinition(TSqlFragment original,TSqlFragment generated,Action<string>? report){
        var formatter=new Sql170ScriptGenerator();
        var parser=new TSql170Parser(true);
        var expected=Tokens(original).ToArray();
        var actual=Tokens(generated).ToArray();
        if(expected.SequenceEqual(actual)){return true;}
        var index=expected.Zip(actual).TakeWhile(static pair=>pair.First==pair.Second).Count();
        report?.Invoke($"定義の差分位置 {index}: {string.Join(" ",expected.Skip(index).Take(8).Select(static token=>token.Text))} / "+
            string.Join(" ",actual.Skip(index).Take(8).Select(static token=>token.Text)));
        return false;

        IEnumerable<(TSqlTokenType Kind,string Text)> Tokens(TSqlFragment fragment){
            formatter.GenerateScript(fragment,out var formatted);
            using var reader=new StringReader(formatted);
            foreach(var token in parser.GetTokenStream(reader,out _)){
                if(token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.EndOfFile){continue;}
                if(token.TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier){
                    yield return (TSqlTokenType.Identifier,Identifier.DecodeIdentifier(token.Text,out _));
                }else{yield return (token.TokenType,token.Text);}
            }
        }
    }

    internal string ToSql(string schema,string procedure){
        var extra=this.ExtraColumns??[];
        if(this.ResultColumns is not [var idResult,var valueResult,..,var startResult,var endResult]||this.ResultColumns.Length!=extra.Length+4||
            this.ValueLength is <1 or >4000||this.TempTable is not {Length:>1}||this.TempTable[0]!='#'||this.TempTable[1]=='#'){
            throw new NotSupportedException("履歴取得手続きの一時表の定義が不正です。");
        }
        var last=Variable(this.LastCutoff);var next=Variable(this.NewCutoff);var endValue=Variable(this.EndVariable);
        var keyVariable=Variable(this.KeyVariable);var startVariable=Variable(this.StartVariable);
        var table=Q(this.SourceSchema)+"."+Q(this.CurrentTable);var archive=Q(this.SourceSchema)+"."+Q(this.HistoryTable);
        var key=Q(this.Key);var value=Q(this.Value);var start=Q(this.Start);
        var history=Q(this.HistoryAlias);var current=Q(this.CurrentAlias);var asOf=Q(this.AsOfAlias);
        var update=Q(this.UpdateAlias);var following=Q(this.NextAlias);var temp=Q(this.TempTable);var cursor=Q(this.Cursor);
        var id=Q(idResult);var text=Q(valueResult);var from=Q(startResult);var to=Q(endResult);
        var insertedFrom=this.CursorEventTime?startVariable:asOf+"."+start;
        var insertedTo=this.CursorEventTime?"NULL":asOf+"."+Q(this.End??"");
        var endNull=this.ExplicitNullableEnd?" NULL":"";
        var names=string.Join(",",this.ResultColumns.Select(Q));
        var types=extra.Select((column,index)=>Q(this.ResultColumns[index+2])+" "+(column.Kind switch{
            ExtraColumnKind.Text when column.Length is >=1 and <=4000=>$"nvarchar({column.Length})",
            ExtraColumnKind.Bit when column.Length==0=>"bit",
            ExtraColumnKind.Binary when column.Length==0=>"varbinary(max)",
            ExtraColumnKind.Integer when column.Length==0=>"int",
            ExtraColumnKind.BigInteger when column.Length==0=>"bigint",
            ExtraColumnKind.Geography when column.Length==0=>"geography",
            ExtraColumnKind.Decimal when column.Length is >=1 and <=38&&column.Scale>=0&&column.Scale<=column.Length=>$"decimal({column.Length},{column.Scale})",
            _=>throw new NotSupportedException("履歴取得手続きの一時表の列型が不正です。")
        })).ToArray();
        var declarations=types.Length==0?"":string.Join(",",types)+",";
        var projected=extra.Length==0?"":string.Join(",",extra.Select(column=>{
            var path=(column.Alias is{} alias?Q(alias):asOf)+"."+Q(column.Source);
            return column.CoalesceZero?$"COALESCE({path},0)":path;
        }))+",";
        var joined=string.Concat((this.Joins??[]).Select(join=>
            $"\n{(join.LeftOuter?"LEFT OUTER JOIN":"INNER JOIN")} {Q(join.Schema)}.{Q(join.Table)} FOR SYSTEM_TIME AS OF {startVariable} AS {Q(join.Alias)}"
            +$" ON {Q(join.LeftAlias)}.{Q(join.LeftColumn)}={Q(join.Alias)}.{Q(join.RightColumn)}"));
        var returnColumns=this.ResultColumns.Select(Q).ToArray();
        foreach(var replacement in this.NullReplacements??[]){
            if(replacement.Ordinal<0||replacement.Ordinal>=returnColumns.Length||replacement.Value is null){
                throw new NotSupportedException("履歴取得手続きの NULL 置換列が不正です。");
            }
            var column=Q(this.ResultColumns[replacement.Ordinal]);
            var literal=(replacement.Unicode?"N":"")+"'"+replacement.Value.Replace("'","''",StringComparison.Ordinal)+"'";
            returnColumns[replacement.Ordinal]=$"ISNULL({column},{literal}) AS {column}";
        }
        if(this.OutputAliases is not null){
            foreach(var (ordinal,alias) in this.OutputAliases){
                if(ordinal<0||ordinal>=returnColumns.Length){throw new NotSupportedException("履歴取得手続きの結果列が不正です。");}
                returnColumns[ordinal]+=" AS "+Q(alias);
            }
        }
        var returned=string.Join(",",returnColumns);
        var dateDeclaration=this.ExcludedInitialDate is{} date
            ?$"\nDECLARE {Variable(date.Variable)} date = '{date.Value.ToString("yyyyMMdd",CultureInfo.InvariantCulture)}';":"";
        var relatedKeys=string.Concat((this.RelatedCursors??[]).Select(item=>$"DECLARE {Variable(item.KeyVariable)} int;\n"));
        var preceding=string.Concat((this.RelatedCursors??[]).Select(item=>{
            var sourceSchema=Q(item.Schema);
            var sourceKey=Q(item.Key);
            var sourceStart=Q(item.Start);
            string Skip(string alias)=>item.SkipInitialDate
                ?$" AND {alias}.{sourceStart}<>{Variable(this.ExcludedInitialDate?.Variable??"")}" :"";
            return CursorSql(Q(item.Name),Variable(item.KeyVariable),sourceSchema+"."+Q(item.CurrentTable),sourceSchema+"."+Q(item.HistoryTable),
                Q(item.CurrentAlias),Q(item.HistoryAlias),sourceKey,sourceStart,Q(item.MatchAlias)+"."+Q(item.MatchColumn),Skip)+"\n";
        }));
        var cursorSql=CursorSql(cursor,keyVariable,table,archive,current,history,key,start,asOf+"."+key,Filter);
        string Filter(string alias)=>this.NonzeroColumn is{} column?" AND "+alias+"."+Q(column)+"<>0":"";
        return $"""
            CREATE PROCEDURE {Q(schema)}.{Q(procedure)} {last} datetime2(7), {next} datetime2(7) WITH EXECUTE AS OWNER AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE {endValue} datetime2(7) = '{this.EndTime.ToString("yyyyMMdd HH:mm:ss.fffffff",CultureInfo.InvariantCulture)}';{dateDeclaration}
                CREATE TABLE {temp} ({id} int, {text} nvarchar({this.ValueLength}), {declarations}{from} datetime2(7), {to} datetime2(7){endNull});
                {relatedKeys}DECLARE {keyVariable} int;
                DECLARE {startVariable} datetime2(7);
                {preceding}{cursorSql}
                CREATE INDEX {Q(this.Index)} ON {temp} ({id},{from});
                UPDATE {update} SET {to}=COALESCE((SELECT MIN({from}) FROM {temp} AS {following}
                    WHERE {following}.{id}={update}.{id} AND {following}.{from}>{update}.{from}),{endValue})
                FROM {temp} AS {update};
                SELECT {returned} FROM {temp} ORDER BY {from};
                DROP TABLE {temp};
                RETURN 0;
            END;
            """;

        string CursorSql(string cursorName,string targetVariable,string currentSource,string archivedSource,string currentName,string archivedName,
            string candidateKey,string candidateStart,string matchingColumn,Func<string,string> condition)=>$"""
                DECLARE {cursorName} CURSOR FAST_FORWARD READ_ONLY FOR
                    SELECT {archivedName}.{candidateKey},{archivedName}.{candidateStart} FROM {archivedSource} AS {archivedName}
                    WHERE {archivedName}.{candidateStart}>{last} AND {archivedName}.{candidateStart}<={next}{condition(archivedName)}
                    UNION ALL
                    SELECT {currentName}.{candidateKey},{currentName}.{candidateStart} FROM {currentSource} AS {currentName}
                    WHERE {currentName}.{candidateStart}>{last} AND {currentName}.{candidateStart}<={next}{condition(currentName)}
                    ORDER BY {candidateStart};
                OPEN {cursorName};
                FETCH NEXT FROM {cursorName} INTO {targetVariable},{startVariable};
                WHILE @@FETCH_STATUS=0
                BEGIN
                    INSERT {temp} ({names})
                    SELECT {asOf}.{key},{asOf}.{value},{projected}{insertedFrom},{insertedTo}
                    FROM {table} FOR SYSTEM_TIME AS OF {startVariable} AS {asOf}{joined}
                    WHERE {matchingColumn}={targetVariable};
                    FETCH NEXT FROM {cursorName} INTO {targetVariable},{startVariable};
                END;
                CLOSE {cursorName};
                DEALLOCATE {cursorName};
                """;
    }

    private static string Q(string name)=>!string.IsNullOrWhiteSpace(name)?SqlServerSchemaScript.Quote(name):
        throw new NotSupportedException("履歴取得手続きの識別子が指定されていません。");
    private static string Variable(string name)=>name is {Length:>1}&&name[0]=='@'&&
        name.AsSpan(1).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_")<0?name:
        throw new NotSupportedException("履歴取得手続きの変数名が不正です。");
}
