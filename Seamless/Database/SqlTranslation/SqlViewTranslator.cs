using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
namespace Seamless.Database.SqlTranslation;
/// <summary>訳したビューの列。</summary>
public sealed record ViewColumn(string Name,string CSharpName,SqlTypeDescriptor Type,string CSharpType);
/// <summary>
/// 1つのビューを訳した結果。訳せたときは、行の型(<see cref="RowTypeSource"/>)と、
/// 読み取りの入口への拡張プロパティ(<see cref="MemberSource"/>)を持つ。訳せなければ診断だけを持つ。
/// </summary>
public sealed record ViewTranslation(string Schema,string Name,string? RowType,string? RowTypeSource,string? MemberSource,IReadOnlyList<ViewColumn> Columns,IReadOnlyList<TranslationDiagnostic> Diagnostics){
    /// <summary>訳せたか(未対応の診断が無いか)。</summary>
    public bool Succeeded=>this.MemberSource is not null&&this.Diagnostics.All(static diagnostic=>diagnostic.Severity!=TranslationSeverity.Unsupported);
}
/// <summary>
/// T-SQL のビューの定義(CREATE VIEW)を、読み取りの入口への拡張プロパティへ訳す。
/// 行が重ならないと証明できるビューは ISet、重なりうるビューは IEnumerable を返す(<see cref="RowRepetition"/>)。
/// 出力は FLinq が呼び出し側へ展開できる形(Seamless.Linq.Set と System.Linq.Enumerable の演算と、値の関数の部品の呼び出し)だけにする。
/// </summary>
public sealed class SqlViewTranslator(TranslationCatalog catalog){
    internal const string ExpandViewPredicateSwitch="Seamless.SqlTranslation.CompareExpandedViewPredicate";
    internal const string EarlyIntegerJoinPredicateSwitch="Seamless.SqlTranslation.CompareEarlyIntegerJoinPredicate";
    internal const string ImportedLeftPrimaryKeySwitch="Seamless.SqlTranslation.CompareImportedLeftPrimaryKey";
    internal const string CorrelatedIntegerCountSwitch="Seamless.SqlTranslation.CompareCorrelatedIntegerCount";
    private readonly TranslationCatalog catalog=catalog;
    internal Func<string,string,string?>? ViewDefinition{get;init;}
    /// <summary>ビューを1つ訳す。</summary>
    public ViewTranslation Translate(string schema,string name,string definition)=>this.Translate(schema,name,definition,false);
    internal ViewTranslation Translate(string schema,string name,string definition,bool preserveDuplicateRows,bool useClrResultTypes=false){
        var diagnostics=new List<TranslationDiagnostic>();
        try{
            var (query,columnNames,xmlNamespaces)=Parse(definition);
            var binder=new SqlBinder(this.catalog,xmlNamespaces);
            var bound=binder.BindQuery(query,null);
            bound=binder.Unify(bound);
            diagnostics.AddRange(binder.Warnings);
            var items=bound.Items;
            if(columnNames is not null){
                if(columnNames.Count!=items.Count){
                    throw new TranslationUnsupportedException("SQLT130","ビューの列の名前の数が、SELECT の列の数と違う(本物ではエラー 8159)。",1,1);
                }
            }
            // 名前は取込の生成器と同じ規則で付ける。目録にこのビューがあれば、その名前と行の型を使う。
            var schemaName=this.catalog.SchemaIdentifier(schema);
            var typeName=CSharpNames.Identifier(name);
            var rowType=$"global::{this.catalog.RootNamespace}.Views.{schemaName}.{typeName}";
            if(this.catalog.Find(schema,name) is{IsView:true} known){
                typeName=known.Access[(known.Access.LastIndexOf('.')+1)..];
                rowType=known.RowType;
            }
            var names=new CSharpNameScope();
            names.Reserve(typeName);
            names.Reserve(SqlColumnDeclarations.Field);
            var columns=new List<ViewColumn>();
            for(var index=0;index<items.Count;index++){
                var columnName=columnNames?[index]??items[index].Name;
                if(columnName.Length==0){
                    throw new TranslationUnsupportedException("SQLT131",$"{index+1}番目の列に名前が無い(本物ではエラー 4511)。",1,1);
                }
                var unique=names.Get(columnName);
                var type=items[index].Expression.Type;
                if(SqlTypeRules.IsNull(type)){
                    type=SqlTypeRules.Int;
                }
                var csharpType=useClrResultTypes?type.Name switch{
                    "xml"=>"global::Seamless.Database.SqlXmlValue?",
                    "money"=>"global::Seamless.Database.SqlServer.Types.Money?",
                    "smallmoney"=>"global::Seamless.Database.SqlServer.Types.SmallMoney?",
                    _=>CSharpEmitter.OutputType(type)
                }:CSharpEmitter.OutputType(type);
                columns.Add(new(columnName,unique,type,csharpType));
            }
            var declarations=new StringBuilder();
            for(var index=0;index<columns.Count;index++){
                var column=columns[index];
                if(column.Type.Name is "smallint" or "tinyint" or "int" or "bigint" or "uniqueidentifier" or "hierarchyid" or "geometry" or "geography"){continue;}
                if(useClrResultTypes&&(UsesClrResultType(column.Type)||bound is BoundSelect&&items[index].Expression is BoundCall{
                    Method:"global::Seamless.Database.SqlServer.Functions.XmlFunctions.DecimalValue"})){continue;}
                SqlColumnDeclarations.Append(declarations,column.CSharpName,new(column.Type.Length??-1,column.Type.Name){
                    Precision=column.Type.Precision??-1,Scale=column.Type.Scale??-1
                },"    ");
            }
            var rowSource=$"public readonly record struct {typeName}({string.Join(",",columns.Select(static column=>
                // [名前] 列の SQL の名前は識別子。違うときだけ SqlName で持つ。
                (column.CSharpName.TrimStart('@')==column.Name?"":$"[property:global::Seamless.Database.SqlName({CSharpNames.String(column.Name)})]")+
                (column.Type.Collation is{} collation&&SqlTypeRules.IsString(column.Type)
                    ?$"[property:global::Seamless.Database.Collation({CSharpNames.String(collation)})]":"")+
                $"{column.CSharpType} {column.CSharpName}"))})"+
                (declarations.Length==0?";":$"{{\ninternal static readonly global::Seamless.Database.TableColumnRule[] {SqlColumnDeclarations.Field}=[\n{declarations}];\n}}");
            var original=bound;
            var requiresDefaultDateTime=false;
            var fixedComparison=AppContext.TryGetSwitch(ExpandViewPredicateSwitch,out var compare)&&compare;
            if(preserveDuplicateRows&&this.ViewDefinition is not null&&(fixedComparison||this.catalog.UseNamespaceReaders)){
                var candidate=this.WithExpandedViewPredicate(bound,out requiresDefaultDateTime);
                if(fixedComparison||requiresDefaultDateTime){bound=candidate;}
            }
            var types=columns.Select(static column=>column.Type).ToList();
            var asSet=RowRepetition.ReturnsSet(original);
            var expression=new CSharpEmitter(offerImportedLeftPrimaryKey:this.catalog.UseNamespaceReaders){TextRules=this.catalog.TextRules}
                .Query(bound,rowType,types,asSet,useClrResultTypes);
            if(requiresDefaultDateTime){
                var unchanged=new CSharpEmitter(offerImportedLeftPrimaryKey:this.catalog.UseNamespaceReaders){TextRules=this.catalog.TextRules}
                    .Query(original,rowType,types,asSet,useClrResultTypes);
                var site=CSharpNames.String(schema+"."+name);
                var choice=fixedComparison
                    ?$"global::Seamless.Database.SqlServer.Functions.SqlTemporal.CanUseDefaultDateTimeForPredicatePushdown({site})"
                    :$"{this.catalog.ContainerType}.__ChooseExpandedPredicate(q.Database,{site})";
                expression=$"({choice}?({expression}):({unchanged}))";
            }
            // [名前] ビューの名前はプロパティ名、スキーマは受け手(<スキーマ>.IReader)。SQL の名前が違うときだけ SqlName で持つ。
            var sqlName=typeName.TrimStart('@')==name?"":$"[global::Seamless.Database.SqlName({CSharpNames.String(name)})]";
            var rows="global::System.Collections.Generic.IEnumerable";
            if(asSet){rows="global::Seamless.Collections.ISet";}
            var member=$"{sqlName}public {rows}<{rowType}> {typeName}=>{expression};";
            return new(schema,name,rowType,rowSource,member,columns,diagnostics);
        }catch(TranslationUnsupportedException error){
            diagnostics.Add(error.Diagnostic);
            return new(schema,name,null,null,null,[],diagnostics);
        }
    }

    private static bool UsesClrResultType(SqlTypeDescriptor type)=>type.Name switch{
        "bit" or "date" or "real" or "nchar" or "nvarchar" or "datetime" or "smalldatetime" or "xml" or "money" or "smallmoney"=>true,
        "float"=>type.Precision is null or 53,
        "time" or "datetime2" or "datetimeoffset"=>type.Scale is null or 7,
        "varbinary"=>type.Length is null or -1,
        _=>false
    };
    /// <summary>訳したビューをまとめて1つの C# ファイルにする。訳せなかったものは含めない。</summary>
    /// <param name="textRules">文字の比べ方の型も、このファイルに入れるか。ビューだけを組み立てるときに使う。</param>
    public string SourceFile(IEnumerable<ViewTranslation> translations,bool textRules=false){
        var succeeded=translations.Where(static translation=>translation.Succeeded).ToList();
        var builder=new StringBuilder();
        builder.Append("#nullable enable\n#pragma warning disable CS8981\n");
        foreach(var schema in succeeded.GroupBy(translation=>this.catalog.SchemaIdentifier(translation.Schema))){
            builder.Append($"\nnamespace {this.catalog.RootNamespace}.Views.{schema.Key}{{\n");
            foreach(var translation in schema){
                builder.Append("    ").Append(translation.RowTypeSource).Append('\n');
            }
            builder.Append("}\n");
        }
        var extensionNamespace=this.catalog.UseNamespaceReaders?"Extensions":"Queries";
        builder.Append($"\nnamespace {this.catalog.RootNamespace}.{extensionNamespace}{{\n    using global::Seamless.Linq;\n");
        if(this.catalog.UseNamespaceReaders){builder.Append("    using global::System.Linq;\n");}
        if(!this.catalog.UseNamespaceReaders&&this.catalog.ScalarRoutines.Count!=0){
            builder.Append($"    using global::{this.catalog.RootNamespace}.Functions;\n");
        }
        foreach(var schema in succeeded.GroupBy(static translation=>translation.Schema,StringComparer.OrdinalIgnoreCase)){
            var extensionClass=this.catalog.SchemaIdentifier(schema.Key)+(this.catalog.UseNamespaceReaders?"":"Views");
            builder.Append($"    public static partial class {extensionClass}{{\n");
            builder.Append($"        extension({this.catalog.ReaderType(schema.Key)} q){{\n");
            foreach(var translation in schema){
                builder.Append("            ").Append(translation.MemberSource).Append('\n');
            }
            builder.Append("        }\n    }\n");
        }
        builder.Append("}\n");
        if(textRules){builder.Append(TextRuleSource.Create(this.catalog.RootNamespace,this.catalog.DatabaseCollation,[builder.ToString()]));}
        return builder.ToString();
    }
    private BoundQuery WithExpandedViewPredicate(BoundQuery query,out bool requiresDefaultDateTime){
        requiresDefaultDateTime=false;
        if(query is not BoundSelect{From:BoundTableFrom {Row.Relation.IsView:true,AsOf:null} source,
            Where:BoundComparison {Operation:"Equal" or "NotEqual" or "Less" or "LessOrEqual" or "Greater" or "GreaterOrEqual"} predicate,
            HasAggregates:false,Distinct:false,GroupBy.Count:0,Having:null} consumer
            ||this.ViewDefinition?.Invoke(source.Row.Relation.Schema,source.Row.Relation.Name) is not{} definition){
            return query;
        }
        try{
            var (parsed,explicitColumns,xml)=Parse(definition);
            var binder=new SqlBinder(this.catalog,xml);
            if(binder.Unify(binder.BindQuery(parsed,null)) is not BoundSelect{HasAggregates:false,Distinct:false,GroupBy.Count:0,
                Having:null,Where:null,From:BoundJoinFrom} view||view.Items.Count!=source.Row.Relation.Columns.Count
                ||(explicitColumns is not null&&explicitColumns.Count!=view.Items.Count)
                ||!view.Items.Zip(source.Row.Relation.Columns).All(static pair=>SameType(pair.First.Expression.Type,pair.Second.Type))
                ||!IsSafeJoin(view.From)){
                return query;
            }
            var needsDateTimeGuard=!view.Items.All(static item=>IsSafeScalar(item.Expression));
            if(needsDateTimeGuard&&!view.Items.All(static item=>IsSafeProjectionScalar(item.Expression,defaultDateTimeValid:true))){
                return query;
            }
            if(!TryBindPredicate(predicate.Left,predicate.Right,out var column,out var left,out var right)){
                if(!TryBindPredicate(predicate.Right,predicate.Left,out column,out right,out left)){return query;}
            }
            if(ReplaceInput(view.From,column.Row,predicate with{Left=left,Right=right}) is not{} filtered){return query;}
            var expanded=new BoundExpandedViewFrom(source.Row,view with{From=filtered}){Prefix=source.Prefix};
            requiresDefaultDateTime=needsDateTimeGuard;
            return consumer with{From=expanded,Where=null};

            bool TryBindPredicate(BoundExpression operand,BoundExpression constant,out BoundColumn column,
                out BoundExpression rebound,out BoundExpression fixedValue){
                column=null!;rebound=null!;fixedValue=null!;
                if(!SqlTypeRules.IsInteger(operand.Type)||!SqlTypeRules.IsInteger(constant.Type)||!IsSafeIntegerLiteral(constant)){return false;}
                var current=operand;
                while(current is BoundConvert conversion&&IsSafeWidening(conversion)){current=conversion.Operand;}
                if(current is not BoundColumn reference||!ReferenceEquals(reference.Row,source.Row)){return false;}
                for(var index=0;index<view.Items.Count;index++){
                    var name=explicitColumns?[index]??view.Items[index].Name;
                    if(!string.Equals(name,reference.Column.Name,StringComparison.OrdinalIgnoreCase)){continue;}
                    if(view.Items[index].Expression is not BoundColumn origin||!SameType(origin.Type,reference.Type)){return false;}
                    column=origin;
                    rebound=Substitute(operand,origin);
                    fixedValue=constant;
                    return true;
                }
                return false;
            }
        }catch(TranslationUnsupportedException){
            return query;
        }
    }
    internal static bool SameType(SqlTypeDescriptor expression,SqlTypeDescriptor declared)=>
        NormalizeIntegerStorageWidth(expression)==NormalizeIntegerStorageWidth(declared);

    private static SqlTypeDescriptor NormalizeIntegerStorageWidth(SqlTypeDescriptor type){
        // SQL Server の目録は固定長整数の物理幅も報告する。演算の戻り型の幅は型名で決まる。
        var width=type.Name switch{"tinyint"=>1,"smallint"=>2,"int"=>4,"bigint"=>8,_=>0};
        return width!=0&&type.Length==width?type with{Length=null}:type;
    }

    private static BoundExpression Substitute(BoundExpression expression,BoundColumn column)=>expression switch{
        BoundConvert conversion=>conversion with{Operand=Substitute(conversion.Operand,column)},
        _=>column
    };
    private static BoundFrom? ReplaceInput(BoundFrom source,RowBinding row,BoundExpression filter){
        if(source is BoundTableFrom table&&ReferenceEquals(table.Row,row)){return new BoundFilteredTableFrom(table,filter){Prefix=table.Prefix};}
        if(source is not BoundJoinFrom join){return null;}
        if(ReplaceInput(join.Left,row,filter) is{} left){return join with{Left=left};}
        if(ReplaceInput(join.Right,row,filter) is{} right){return join with{Right=right};}
        return null;
    }
    private static bool IsSafeJoin(BoundFrom source)=>source switch{
        BoundTableFrom{AsOf:null,Row.Relation.IsView:false,Row.LocalSource:null}=>true,
        BoundJoinFrom{Kind:JoinKind.Inner,Condition:{} condition} join=>
            IsSafeJoinCondition(condition)&&IsSafeJoin(join.Left)&&IsSafeJoin(join.Right),
        _=>false
    };
    private static bool IsSafeJoinCondition(BoundExpression expression)=>expression switch{
        BoundLogical{Operation:'&'} conjunction=>IsSafeJoinCondition(conjunction.Left)&&IsSafeJoinCondition(conjunction.Right),
        BoundComparison{Operation:"Equal"} equal=>SqlTypeRules.IsInteger(equal.Left.Type)&&SqlTypeRules.IsInteger(equal.Right.Type)
            &&IsSafeScalar(equal.Left)&&IsSafeScalar(equal.Right),
        _=>false
    };
    private static bool IsSafeScalar(BoundExpression expression)=>IsSafeProjectionScalar(expression,defaultDateTimeValid:false);

    private static bool IsSafeProjectionScalar(BoundExpression expression,bool defaultDateTimeValid){
        bool Safe(BoundExpression value)=>IsSafeProjectionScalar(value,defaultDateTimeValid);
        return expression switch{
            BoundColumn or BoundLiteral=>true,
            BoundConvert{Style:-1} conversion=>Safe(conversion.Operand),
            BoundConvert conversion=>IsSafeWidening(conversion)&&Safe(conversion.Operand)
                ||defaultDateTimeValid&&IsSafeTemporalArgument(conversion),
            BoundCoalesce coalesce=>coalesce.Items.All(Safe),
            BoundCase conditional=>conditional.Branches.All(branch=>Safe(branch.When)&&Safe(branch.Then))
                &&(conditional.Else is null||Safe(conditional.Else)),
            BoundComparison comparison=>SqlTypeRules.IsExactNumeric(comparison.Left.Type)&&SqlTypeRules.IsExactNumeric(comparison.Right.Type)
                &&Safe(comparison.Left)&&Safe(comparison.Right),
            BoundLogical logical=>Safe(logical.Left)&&Safe(logical.Right),
            BoundCall call when defaultDateTimeValid=>IsSafeDateCall(call),
            // 有効な日時の年差は ±9,998、ここで許す定数を引いても Int32 を超えない。
            BoundArithmetic{Operation:'-',Type.Name:"int",Left:BoundCall yearDifference,
                Right:BoundLiteral{Type.Name:"int",Code:"(int?)1"}} when defaultDateTimeValid=>IsSafeYearDifference(yearDifference),
            _=>false
        };
    }

    private const string SqlFunctions="global::Seamless.Database.SqlServer.Functions.";
    private const string DateFunctions=SqlFunctions+"DateAndTimeFunctions.";
    private const string GetDateFunction=DateFunctions+"GetDate";
    private const string DayFunction=DateFunctions+"Day";
    private const string MonthFunction=DateFunctions+"Month";
    private const string DefaultSqlSession=SqlFunctions+"SqlSession.Default";
    private const string YearDatePart=SqlFunctions+"SqlDatePart.Year";

    private static bool IsSafeDateCall(BoundCall call)=>IsDefaultGetDate(call)
        ||(call.Method is DayFunction or MonthFunction
            &&call.Arguments is [{Expression:{} date,Code:null,Cast:null}]&&IsSafeTemporalArgument(date))
        ||IsSafeYearDifference(call);

    private static bool IsDefaultGetDate(BoundExpression expression)=>expression is BoundCall{
        Method:GetDateFunction,Arguments:[{Expression:null,Code:DefaultSqlSession,Cast:null}]
    };

    private static bool IsSafeYearDifference(BoundCall call)=>
        call.Method==DateFunctions+"DateDiff"&&call.Arguments is [
            {Expression:null,Code:YearDatePart,Cast:null},
            {Expression:{} start,Code:null,Cast:null},
            {Expression:{} end,Code:null,Cast:null}]
        &&IsSafeTemporalArgument(start)&&IsSafeTemporalArgument(end);

    private static bool IsSafeTemporalArgument(BoundExpression expression)=>expression switch{
        BoundColumn{Type.Name:"date"}=>true,
        BoundConvert{Style:0,Type.Name:"date",Operand:{Type.Name:"date"} source}=>IsSafeTemporalArgument(source),
        BoundConvert{Style:0,Type.Name:"datetime",Operand:{} source}=>IsDefaultGetDate(source),
        _=>IsDefaultGetDate(expression)
    };
    private static bool IsSafeWidening(BoundConvert conversion){
        static int Width(SqlTypeDescriptor type)=>type.Name switch{"tinyint"=>1,"smallint"=>2,"int"=>4,"bigint"=>8,_=>0};
        var width=Width(conversion.Operand.Type);
        if(conversion.Style!=0){return false;}
        if(conversion.Type is {Name:"decimal",Precision:>0 and <=28 and var precision,Scale:{} scale}){
            var (integerDigits,fractionDigits)=conversion.Operand.Type.Name switch{
                "money"=>(15,4),
                "smallmoney"=>(6,4),
                "decimal" when conversion.Operand.Type is {Precision:>0 and <=28 and var sourcePrecision,Scale:{} sourceScale}
                    =>(sourcePrecision-sourceScale,(int)sourceScale),
                _=>(width switch{1=>3,2=>5,4=>10,8=>19,_=>int.MaxValue},0)
            };
            return scale>=fractionDigits&&precision-scale>=integerDigits;
        }
        // money/smallmoney の整数部に収まる整数型だけを、丸めや範囲外例外のない変換として扱う。
        return width>0&&(conversion.Type.Name switch{
            "money"=>width<=4,
            "smallmoney"=>width<=2,
            _=>width<=Width(conversion.Type)
        });
    }
    private static bool IsSafeIntegerLiteral(BoundExpression expression){
        if(expression is BoundLiteral literal){return SqlTypeRules.IsInteger(literal.Type);}
        if(expression is not BoundConvert conversion){return false;}
        if(IsSafeWidening(conversion)){return IsSafeIntegerLiteral(conversion.Operand);}
        // 文字列から整数にする場合、ASCIIの符号・数字だけで範囲内の定数に絞る。
        if(conversion is not{Style:0,Operand:BoundLiteral text}||!SqlTypeRules.IsString(text.Type)
            ||text.Code.Length<3||text.Code[0]!='"'||text.Code[^1]!='"'
            ||!long.TryParse(text.Code.AsSpan(1,text.Code.Length-2),global::System.Globalization.NumberStyles.AllowLeadingSign,
                global::System.Globalization.CultureInfo.InvariantCulture,out var number)){return false;}
        return conversion.Type.Name switch{
            "tinyint"=>number is >=byte.MinValue and <=byte.MaxValue,
            "smallint"=>number is >=short.MinValue and <=short.MaxValue,
            "int"=>number is >=int.MinValue and <=int.MaxValue,
            "bigint"=>true,
            _=>false
        };
    }

    private static (QueryExpression Query,IList<string>? Columns,string XmlNamespaces) Parse(string definition){
        var parser=new TSql170Parser(true);
        var fragment=global::Seamless.Database.Query.ScriptDomQuerySyntax.Parse(parser,definition,out var errors);
        if(errors.Count>0){
            var error=errors[0];
            throw new TranslationUnsupportedException("SQLT002",$"構文の誤り: {error.Message}",error.Line,error.Column);
        }
        if(fragment is not TSqlScript script||script.Batches.Count!=1||script.Batches[0].Statements.Count!=1){
            throw new TranslationUnsupportedException("SQLT003","CREATE VIEW の文が1つではない。",1,1);
        }
        var statement=script.Batches[0].Statements[0];
        SelectStatement select;
        IList<string>? columns=null;
        if(statement is ViewStatementBody view){
            select=view.SelectStatement;
            if(view.Columns.Count>0){
                columns=view.Columns.Select(static column=>column.Value).ToList();
            }
        }else if(statement is SelectStatement plain){
            select=plain;
        }else{
            throw SqlBinder.Unsupported(statement,"SQLT003",statement.GetType().Name);
        }
        var namespaces="";
        if(select.WithCtesAndXmlNamespaces is{} with){
            if(with.CommonTableExpressions.Count>0||with.ChangeTrackingContext is not null){
                throw SqlBinder.Unsupported(select,"SQLT004","WITH の共通テーブル式(段階3)");
            }
            // WITH XMLNAMESPACES は、xml のメソッドの XQuery の先頭の宣言にする。
            if(with.XmlNamespaces is{} xml){
                var builder=new global::System.Text.StringBuilder();
                foreach(var element in xml.XmlNamespacesElements){
                    switch(element){
                        case XmlNamespacesAliasElement alias:
                            builder.Append($"declare namespace {alias.Identifier.Value}=\"{alias.String.Value}\";");
                            break;
                        case XmlNamespacesDefaultElement @default:
                            builder.Append($"declare default element namespace \"{@default.String.Value}\";");
                            break;
                    }
                }
                namespaces=builder.ToString();
            }
        }
        return (select.QueryExpression,columns,namespaces);
    }
}
