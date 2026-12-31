using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Transfer;

/// <summary>書き出す表1つ。<paramref name="ObjectName"/> はコンテナからたどる表の名前(「スキーマ.表」の C# の名前)。</summary>
public sealed record ExportTable(string ObjectName,string Schema,string Name,IReadOnlyList<ExportColumn> Columns){
    /// <summary>このままでは書き出せない(回避策を選ぶか、外す必要がある)。理由は報告の Issues にある。</summary>
    public bool Blocked{get;init;}
}

/// <summary>書き出す列1つ。行の型のプロパティと、書き出し先の列名。</summary>
public sealed record ExportColumn(string PropertyName,string Name);

/// <summary>スキーマ付きオブジェクト名と定義。取り込み履歴から識別子のみを読む場合は本文が空。</summary>
public sealed record ExportSourceDefinition(string Schema,string Name,string Definition){
    /// <summary>1つの定義が複数の文になる製品で、Definition の後に続けて実行する文。</summary>
    internal IReadOnlyList<string> Following{get;init;}=[];
    internal string? OwnershipStatement{get;init;}
}

/// <summary>Seamless の DB の定義を、製品に依存しない目録に読み直した結果。</summary>
public sealed record SeamlessCatalog(DatabaseCatalog Catalog,IReadOnlyList<ExportTable> Tables,IReadOnlyList<ExportSourceDefinition> Views,IReadOnlyList<CompatibilityIssue> Issues){
    /// <summary>取り込んだ関数・手続きの識別子。</summary>
    public IReadOnlyList<ExportSourceDefinition> Routines{get;init;}=[];
    internal IReadOnlySet<(string Schema,string Table)> FullRowTables{get;init;}=new HashSet<(string,string)>();
}

/// <summary>
/// 生成した DB のコンテナの型から、表・列・型・キー・制約を読み、書き出し用の目録(<see cref="DatabaseCatalog"/>)にする。
/// C# の型と列・表に宣言した SQL の設定を読む。対応できない定義は回避策つきで Issues に入れる。
/// </summary>
public static class SeamlessCatalogReader{

    /// <summary>開いている DB から目録を読む。番号の列には、公開した後も含めて、いちばん後に採番した番号が入る。</summary>
    internal static SeamlessCatalog Read(DatabaseContainer database){
        var catalog=Read(database.GetType());
        var schemas=catalog.Catalog.Schemas.Select(schema=>schema with{Tables=schema.Tables.Select(table=>{
            if(!table.Columns.Any(static column=>column.IsIdentity)){return table;}
            return table with{Columns=table.Columns.Select(column=>column.IsIdentity
                ?column with{InitialIdentityValue=database.ReadIdentityPosition(schema.Name,table.Name,column)}:column).ToArray()};
        }).ToArray()}).ToArray();
        return catalog with{Catalog=catalog.Catalog with{Schemas=schemas}};
    }

    /// <summary>コンテナの型から目録を読む。</summary>
    public static SeamlessCatalog Read(Type containerType){
        ArgumentNullException.ThrowIfNull(containerType);
        FormulaSources? formulas=null;
        var declarations=DatabaseTableDeclaration.Read(containerType);
        var issues=new List<CompatibilityIssue>();
        var tables=new List<(string Schema,TableCatalog Table)>();
        var exports=new List<ExportTable>();
        var byPath=new Dictionary<string,(string Schema,string Name,IReadOnlyList<ExportColumn> Columns)>(StringComparer.Ordinal);
        var pending=new List<(DatabaseTableDeclaration Declaration,string Schema,string Name,IReadOnlyList<ExportColumn> Columns)>();
        foreach(var declaration in declarations){
            var arguments=declaration.Property.PropertyType.GetGenericArguments();
            var rowType=arguments[^1];
            // [名前] スキーマはスキーマ型、表は表のプロパティ(行型の SqlName を写したもの)の名前。Container の直下の表は dbo。
            var (schema,name)=SchemaAndName(declaration);
            var features=SqlTableDeclarations.Read(rowType);
            var blocked=false;
            var columns=new List<ColumnCatalog>();
            var exportColumns=new List<ExportColumn>();
            var shape=GeneratedRecordShape.TryCreate(rowType);
            var properties=DatabaseDefinitionSchema.ReadRowColumns(schema,name,rowType)
                .Select(item=>item.Member).OfType<PropertyInfo>().ToArray();
            var stored=shape?.Columns.ToHashSet(StringComparer.Ordinal);
            var nullability=new NullabilityInfoContext();
            var ordinal=0;
            foreach(var property in properties){
                var declared=SqlColumnDeclarations.Read(property);
                if(declared?.IsSynthetic==true){continue;}
                var columnName=DatabaseNames.Of(property);
                var nullable=Nullable.GetUnderlyingType(property.PropertyType) is not null||!property.PropertyType.IsValueType&&nullability.Create(property).ReadState!=NullabilityState.NotNull;
                var type=declared is not null?DeclaredType(declared,property.PropertyType,nullable):NativeType(property.PropertyType,nullable);
                if(type is null){
                    blocked=true;
                    issues.Add(new(CompatibilityObjectKind.Column,schema,name,columnName,"UNSUPPORTED_TYPE",
                        $"C# の型 {property.PropertyType.FullName} に対応する SQL の型が無い。",
                        [new("ExcludeTable","この表を書き出しから外す。"),new("ChangeType","列の型を、SQL に対応する型(数値・文字列・日時・バイト列など)に変える。")]));
                    continue;
                }
                if(type.Kind==DatabaseTypeKind.String&&property.GetCustomAttribute<CollationAttribute>() is{} columnCollation){
                    type=type with{Collation=columnCollation.Name};
                }
                var calculated=stored is not null&&!stored.Contains(property.Name)&&property.SetMethod is null;
                var rounded=new List<SqlServerConstraintExpression>();
                var narrowed=new List<SqlServerConstraintExpression>();
                var computed=calculated&&(formulas??=ReadFormulas(PublishedSqlObjects.ReadSource(containerType)))
                    .Properties.TryGetValue((rowType.FullName!,property.Name),out var formula)
                    ?TranslateFormula(formula,properties,stored!,containerType,formulas.AnsiWidths,rounded,narrowed):null;
                SqlTypeDescriptor? TypeOf(string column)=>ColumnType(column,properties);
                if(computed is not null&&narrowed.Count>0){
                    // SQL の計算は狭い型のままで、範囲を超えると止まる。この getter は int で計算して答えを返すので、書き出さない。
                    blocked=true;
                    var narrow=SqlComputedTypes.Narrow(narrowed[0],TypeOf)!;
                    issues.Add(new(CompatibilityObjectKind.Column,schema,name,columnName,"UNSUPPORTED_COMPUTED_GETTER",
                        $"計算プロパティ '{columnName}' の計算 {narrowed[0].ToSql()} は、SQL では {SqlComputedTypes.Of(narrowed[0],TypeOf)!.Name} の範囲を超えると止まりますが、C# では int で計算され、答えを返します。",
                        [new("ExcludeTable","この表を書き出しから外す。"),new("CastInGetter",$"範囲を超えたら止めてよければ、getter のその計算を checked(({narrow})(…)) の形にする。NULL になる計算は ({narrow}?) と書く。")]));
                    computed=null;
                }else if(computed is not null&&rounded.Count>0){
                    // SQL は途中の答えの小数の桁を削るが、この getter は削らない。同じ値にならないので、書き出さない。
                    blocked=true;
                    var scale=SqlTypeRules.Shape(SqlComputedTypes.Of(rounded[0],TypeOf)!).Scale;
                    issues.Add(new(CompatibilityObjectKind.Column,schema,name,columnName,"UNSUPPORTED_COMPUTED_GETTER",
                        $"計算プロパティ '{columnName}' の計算 {rounded[0].ToSql()} の答えの小数は {SqlComputedTypes.ExactScale(rounded[0],TypeOf)} 桁になりえますが、SQL では小数 {scale} 桁に丸められ、値が変わります。",
                        [new("ExcludeTable","この表を書き出しから外す。"),new("RoundInGetter",$"丸めてよければ、getter のその計算を Math.Round(…,{scale},MidpointRounding.AwayFromZero) で囲む。")]));
                    if(type is{Kind:DatabaseTypeKind.Decimal,RuntimeType:null}&&declared is null or{Precision:<0}){
                        type=type with{SqlTypeName="decimal",Precision=38,Scale=(byte)Math.Min(28,SqlComputedTypes.ExactScale(computed,TypeOf)),MaximumLength=null};
                    }
                    computed=null;
                }else if(calculated&&computed is null){
                    blocked=true;
                    issues.Add(new(CompatibilityObjectKind.Column,schema,name,columnName,"UNSUPPORTED_COMPUTED_GETTER",
                        $"計算プロパティ '{columnName}' の getter を SQL の式に変換できません。",
                        [new("ExcludeTable","この表を書き出しから外す。")]));
                }
                if(computed is not null&&SqlComputedTypes.Of(computed,TypeOf) is{} formulaType){
                    // C# の decimal と string は、桁と長さを持たない。宣言に無ければ、計算式から決める。
                    if(type is{Kind:DatabaseTypeKind.Decimal,RuntimeType:null}&&declared is null or{Precision:<0}&&SqlTypeRules.IsDecimal(formulaType)){
                        var (precision,scale)=SqlTypeRules.Shape(formulaType);
                        type=type with{SqlTypeName=formulaType.Name,Precision=(byte)precision,Scale=(byte)scale,MaximumLength=null};
                    }else if(type is{Kind:DatabaseTypeKind.String,RuntimeType:null,MaximumLength:null}&&SqlTypeRules.IsString(formulaType)){
                        type=type with{SqlTypeName=formulaType.Name,MaximumLength=formulaType.Length};
                    }
                }
                columns.Add(new(ordinal++,columnName,type,false,ComputedDefinition:computed?.ToSql()){
                    ComputedExpression=computed,IsComputedPersisted=computed is not null&&declared?.IsComputedPersisted==true
                });
                exportColumns.Add(new(property.Name,columnName));
            }
            var featureList=ParseFeatures(features);
            columns=ApplyColumnFeatures(columns,featureList);
            // 明示された [Key] を読む。内部の行番号や、行型の生成器が自動で構成する全列キーは SQL の主キーにしない。
            var keyColumns=DatabaseNames.KeyColumns(rowType);
            var declaredKey=keyColumns.Length>0&&keyColumns.All(column=>exportColumns.Any(item=>item.PropertyName==column.Name))
                ?new PrimaryKeyCatalog("PK_"+name,keyColumns.Select(column=>new KeyColumnCatalog(DatabaseNames.Of(column),false)).ToArray())
                :null;
            var primaryKey=PrimaryKey(featureList)??declaredKey;
            var retainedIndexes=Kind(featureList,"AdditionalIndexes").Select(static feature=>feature.GetProperty("Definition")
                .Deserialize<SqlAdditionalIndex[]>()).SingleOrDefault()??[];
            var (secondaryIndexes,additionalIndexes)=ReadSecondaryIndexes(rowType,name,columns,exportColumns,retainedIndexes);
            var table=new TableCatalog(name,columns,primaryKey,UniqueKeys(featureList),ForeignKeys(featureList),Checks(featureList),
                Triggers(featureList,SqlTableDeclarations.AuthoredTriggers(rowType),containerType,schema,name)){
                SecondaryIndexes=secondaryIndexes,
                TemporalPeriod=Kind(featureList,"TemporalPeriod").Select(static feature=>feature.GetProperty("Definition").Deserialize<SqlTemporalPeriod>()).SingleOrDefault(),
                AdditionalIndexes=additionalIndexes,
                MemoryOptimized=Kind(featureList,"MemoryOptimized").Select(static feature=>feature.GetProperty("Definition").Deserialize<SqlMemoryOptimizedTable>()).SingleOrDefault(),
            };
            tables.Add((schema,table));
            exports.Add(new(declaration.Path,schema,name,exportColumns){Blocked=blocked});
            byPath[declaration.Path]=(schema,name,exportColumns);
            pending.Add((declaration,schema,name,exportColumns));
        }
        // C# の行型への参照を、同じデータベース内の表と列の SQL 名に直す。
        var native=new Dictionary<(string Schema,string Name),List<ForeignKeyCatalog>>();
        foreach(var (declaration,schema,name,columns) in pending){
            var row=declaration.Property.PropertyType.GetGenericArguments()[^1];
            var rules=SqlTableDeclarations.ForeignKeys(row);
            foreach(var key in DatabaseNames.ForeignKeys(row)){
                if(rules.Any(rule=>rule.IsSameReference(key))){continue;}
                Add(key.Referenced,key.Name,key.Columns.Zip(key.ReferencedColumns,(child,parent)=>(child.Name,parent.Name)),null,key.OnDelete,key.OnUpdate);
            }
            foreach(var key in rules){
                Add(key.ReferencedRow,key.Name,key.Columns.Select(pair=>(pair.Column,pair.ReferencedColumn)),key);
            }

            void Add(Type referenced,string? constraintName,IEnumerable<(string Child,string Parent)> pairs,TableForeignKey? options=null,ForeignKeyAction onDelete=ForeignKeyAction.NoAction,ForeignKeyAction onUpdate=ForeignKeyAction.NoAction){
                var parents=pending.Where(item=>item.Declaration.Property.PropertyType.GetGenericArguments()[^1]==referenced).ToArray();
                if(parents.Length!=1){throw new InvalidDataException($"表 {schema}.{name} の外部キーの参照先 {referenced.FullName} を一意に決められません。");}
                var parent=parents[0];
                var sqlPairs=pairs.Select(pair=>(Column:ColumnName(columns,pair.Child),ReferencedColumn:ColumnName(parent.Columns,pair.Parent))).ToArray();
                var fkName=constraintName??DatabaseNames.ForeignKeyName(name,parent.Name,sqlPairs.Select(static pair=>pair.Column));
                if(!native.TryGetValue((schema,name),out var list)){list=[];native.Add((schema,name),list);}
                list.Add(new(fkName,parent.Schema,parent.Name,sqlPairs,TableForeignKey.ActionName(options?.Delete??onDelete),
                    TableForeignKey.ActionName(options?.Update??onUpdate)){
                    IsSystemNamed=options?.IsSystemNamed??false,IsDisabled=options?.IsDisabled??false,IsNotTrusted=options?.IsNotTrusted??false
                });
            }

            string ColumnName(IReadOnlyList<ExportColumn> candidates,string property)=>
                candidates.SingleOrDefault(column=>column.PropertyName==property)?.Name
                ??throw new InvalidDataException($"表 {schema}.{name} の外部キーが参照する列 {property} を書き出せません。");
        }
        var schemas=tables.GroupBy(static item=>item.Schema,StringComparer.Ordinal).Select(group=>new SchemaCatalog(group.Key,group.Select(item=>{
            if(!native.TryGetValue((group.Key,item.Table.Name),out var foreignKeys)){return item.Table;}
            return new TableCatalog(item.Table.Name,item.Table.Columns,item.Table.PrimaryKey,item.Table.UniqueKeys,item.Table.ForeignKeys.Concat(foreignKeys).ToArray(),item.Table.CheckConstraints,item.Table.Triggers){
                CreateDate=item.Table.CreateDate,SecondaryIndexes=item.Table.SecondaryIndexes,TemporalPeriod=item.Table.TemporalPeriod,
                AdditionalIndexes=item.Table.AdditionalIndexes,MemoryOptimized=item.Table.MemoryOptimized
            };
        }).ToArray())).ToArray();
        var usedXmlSchemas=schemas.SelectMany(schema=>schema.Tables).SelectMany(table=>table.Columns)
            .Select(column=>column.Type.RuntimeType is{} type?SchemaXml.Binding(type)?.Schema:null).OfType<Type>();
        var collections=SchemaXml.ReadCollections(containerType.Assembly,usedXmlSchemas);
        var objectSchemas=collections.Select(static item=>item.Schema)
            .Except(schemas.Select(static schema=>schema.Name),StringComparer.Ordinal).Order(StringComparer.Ordinal);
        schemas=[..schemas,..objectSchemas.Select(static name=>new SchemaCatalog(name,[]))];
        var aliases=containerType.GetField("SqlAliases",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlAliasCatalog;
        var sequences=containerType.GetField("SqlSequences",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlSequenceDefinition[];
        var policies=containerType.GetField("SqlSecurityPolicies",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlSecurityPolicy[];
        var security=containerType.GetField("SqlDatabaseSecurity",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlDatabaseSecurity;
        var memoryOptions=containerType.GetField("SqlMemoryOptions",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlMemoryOptimizedDatabase;
        var triggers=containerType.GetField("SqlDatabaseTriggers",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlDatabaseTriggerDefinition[];
        var encryption=containerType.GetField("SqlColumnEncryption",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlColumnEncryptionCatalog;
        var fullText=containerType.GetField("SqlFullText",BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)
            ?.GetValue(null) as SqlFullTextCatalog;
        var columnCollations=schemas.SelectMany(static schema=>schema.Tables).SelectMany(static table=>table.Columns)
            .Where(static column=>column.Type.Kind==DatabaseTypeKind.String)
            .Select(static column=>column.Type.Collation).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var defaultCollation=columnCollations is [var commonCollation]?commonCollation:null;
        var catalog=new DatabaseCatalog(DatabaseNames.ContainerOf(containerType),schemas,defaultCollation){
            XmlSchemaCollections=collections,ImportedSqlAliases=aliases,ImportedSqlSequences=sequences,
            ImportedSqlSecurityPolicies=policies,ImportedSqlDatabaseSecurity=security,ImportedSqlMemoryOptions=memoryOptions,
            ImportedSqlDatabaseTriggers=triggers?.Select(static trigger=>trigger.ToCatalog()).ToArray(),
            ImportedSqlColumnEncryption=encryption,ImportedSqlFullText=fullText
        };
        var fullRowTables=pending.Where(static item=>item.Declaration.Property.PropertyType.GetGenericTypeDefinition()==typeof(Table<>))
            .Select(static item=>(item.Schema,item.Name)).ToHashSet();
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                foreach(var trigger in table.Triggers.Where(trigger=>trigger.UsesAuthoredTriggerBody&&!trigger.IsDisabled)){
                    if(SqlServer.SqlServerImportedDeleteTriggers.Bind(trigger) is null
                        &&!SqlServer.SqlServerImportedAfterTriggers.CanBind(catalog,trigger,fullRowTables)){
                        throw new InvalidDataException($"{schema.Name}.{table.Name}.{trigger.Name} — 公開 C# のトリガー本体を SeamlessDB の実行経路に接続できません。");
                    }
                }
            }
        }
        foreach(var (schema,table) in tables){
            foreach(var trigger in table.Triggers.Where(trigger=>trigger.UsesAuthoredTriggerBody&&!trigger.IsDisabled)){
                var connected=trigger.IsInsteadOf
                    ?SqlServer.SqlServerImportedDeleteTriggers.Bind(trigger) is not null
                    :SqlServer.SqlServerImportedAfterTriggers.CanBind(catalog,trigger,fullRowTables);
                if(!connected){
                    throw new InvalidDataException($"{schema}.{table.Name}.{trigger.Name} — 公開 C# のトリガーを現在の書き込み操作に接続できません。");
                }
            }
        }
        return new(catalog,exports,[],issues){FullRowTables=fullRowTables};
    }

    private sealed record FormulaSources(Dictionary<(string Type,string Property),ExpressionSyntax> Properties,
        Dictionary<(string Type,string Method),int?> AnsiWidths);

    private static FormulaSources ReadFormulas(PublishedSqlObjects? source){
        var formulas=new Dictionary<(string Type,string Property),ExpressionSyntax>();
        var widths=new Dictionary<(string Type,string Method),int?>();
        if(source is null){return new(formulas,widths);}
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines);
        foreach(var file in source.Files){
            var root=CSharpSyntaxTree.ParseText(file.Content,options,file.Path).GetRoot();
            foreach(var property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>()){
                if(property.Parent is not TypeDeclarationSyntax type||type.Parent is TypeDeclarationSyntax
                    ||type is not (StructDeclarationSyntax or RecordDeclarationSyntax)
                    ||!property.Modifiers.Any(SyntaxKind.PublicKeyword)||property.Modifiers.Any(SyntaxKind.StaticKeyword)){continue;}
                var getter=property.AccessorList?.Accessors is [var accessor]&&accessor.IsKind(SyntaxKind.GetAccessorDeclaration)
                    ?accessor:null;
                var expression=property.ExpressionBody?.Expression??getter?.ExpressionBody?.Expression
                    ??(getter?.Body?.Statements is [ReturnStatementSyntax { Expression:{} result }]?result:null);
                if(expression is null){continue;}
                formulas[(TypeName(type),property.Identifier.ValueText)]=expression;
            }
            foreach(var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>()){
                if(method.Parent is not ClassDeclarationSyntax type||type.Parent is TypeDeclarationSyntax
                    ||!method.Modifiers.Any(SyntaxKind.StaticKeyword)||!method.Identifier.ValueText.StartsWith("__ImportedScalar_",StringComparison.Ordinal)){continue;}
                var key=(TypeName(type),method.Identifier.ValueText);
                var width=SqlServerRoutineCompiler.BoundedAnsiResultWidth(method.Body,method.ExpressionBody?.Expression);
                if(!widths.TryAdd(key,width)){widths[key]=null;}
            }
        }
        return new(formulas,widths);

        static string TypeName(TypeDeclarationSyntax type)=>string.Join(".",type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
            .Select(item=>string.Join(".",item.Name.DescendantTokens().Where(token=>token.IsKind(SyntaxKind.IdentifierToken))
                .Select(token=>token.ValueText))).Append(type.Identifier.ValueText));
    }

    private static SqlServerConstraintExpression? TranslateFormula(ExpressionSyntax syntax,PropertyInfo[] properties,IReadOnlySet<string> stored,Type containerType,
        IReadOnlyDictionary<(string Type,string Method),int?> ansiWidths,List<SqlServerConstraintExpression> rounded,List<SqlServerConstraintExpression> narrowed){
        switch(syntax){
            case ParenthesizedExpressionSyntax parentheses:
                return Translate(parentheses.Expression);
            case CheckedExpressionSyntax checkedExpression when checkedExpression.IsKind(SyntaxKind.CheckedExpression):
                return Translate(checkedExpression.Expression);
            case IdentifierNameSyntax identifier:
                return Column(identifier.Identifier.ValueText);
            case MemberAccessExpressionSyntax { Expression:ThisExpressionSyntax,Name:IdentifierNameSyntax member }:
                return Column(member.Identifier.ValueText);
            case LiteralExpressionSyntax literal when literal.Token.Value is int integer:
                return new(SqlConstraintOperation.Int32,Integer:integer);
            case LiteralExpressionSyntax literal when literal.Token.Value is decimal number&&number>=0:
                return new(SqlConstraintOperation.Number,Literal:number.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
            case MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Value",Expression:PostfixUnaryExpressionSyntax{Operand:InvocationExpressionSyntax fitted} present}
                when present.IsKind(SyntaxKind.SuppressNullableWarningExpression)&&Rounding(fitted) is{} value:
                return value;
            case CastExpressionSyntax cast when Narrowing(cast) is{} value:
                return value;
            case InvocationExpressionSyntax call when Rounding(call) is{} value:
                return value;
            case InvocationExpressionSyntax call when JsonFormula(call) is{} json:
                return json;
            case InvocationExpressionSyntax call when Equivalent(call.Expression,"global::Seamless.Database.SqlServer.Functions.ConversionFunctions.TryIsoDateTime2")
                && call.ArgumentList.Arguments is [{Expression:InvocationExpressionSyntax inputJson},{Expression:LiteralExpressionSyntax{Token.Value:int scale}}]
                && scale is >=0 and <=7&&JsonFormula(inputJson) is {Operation:SqlConstraintOperation.JsonValue} value:
                return new(SqlConstraintOperation.TryConvertDateTime2,value,new(SqlConstraintOperation.Int32,Integer:126),Integer:scale);
            case InvocationExpressionSyntax call when Equivalent(call.Expression,"global::Seamless.Database.SqlServer.Functions.StringFunctions.Concat"):
                if(call.ArgumentList.Arguments.Count is <2 or >254){return null;}
                var arguments=new List<SqlServerConstraintExpression>();
                foreach(var argument in call.ArgumentList.Arguments){
                    if(argument.Expression is LiteralExpressionSyntax{Token.Value:string literal}){
                        arguments.Add(new(SqlConstraintOperation.String,Literal:literal,Unicode:true));
                    }else if(TextProperty(argument.Expression) is{} property){
                        arguments.Add(new(SqlConstraintOperation.Column,Column:DatabaseNames.Of(property)));
                    }else{return null;}
                }
                return new(SqlConstraintOperation.Concat,Arguments:arguments.ToArray());
            case ConditionalExpressionSyntax
                {Condition:IsPatternExpressionSyntax{Expression:{} probe,Pattern:ConstantPatternSyntax{Expression:LiteralExpressionSyntax nil}},
                    WhenTrue:{} whenNull,WhenFalse:{} whenPresent}
                when nil.IsKind(SyntaxKind.NullLiteralExpression)&&StoredProperty(probe) is{} column
                    &&Equivalent(whenNull,"global::Seamless.Database.SqlServer.Types.Bit.Zero")
                    &&Equivalent(whenPresent,"global::Seamless.Database.SqlServer.Types.Bit.One"):
                return new(SqlConstraintOperation.Conditional,
                    new(SqlConstraintOperation.IsNull,Left:new(SqlConstraintOperation.Column,Column:DatabaseNames.Of(column))),
                    new(SqlConstraintOperation.ConvertBit,Left:new(SqlConstraintOperation.Int32,Integer:0)),
                    Alternative:new(SqlConstraintOperation.ConvertBit,Left:new(SqlConstraintOperation.Int32,Integer:1)));
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.CoalesceExpression)
                &&binary.Left is CastExpressionSyntax{Type:NullableTypeSyntax{ElementType:PredefinedTypeSyntax numeric}} input
                &&binary.Right is CastExpressionSyntax{Type:PredefinedTypeSyntax fallbackType} fallback
                &&numeric.Keyword.IsKind(fallbackType.Keyword.Kind())
                &&numeric.Keyword.Kind() is SyntaxKind.ByteKeyword or SyntaxKind.ShortKeyword or SyntaxKind.IntKeyword or SyntaxKind.LongKeyword or SyntaxKind.DecimalKeyword:
                return Translate(input.Expression) is{} nullable
                    &&Translate(fallback.Expression) is{} replacement&&replacement.TryExactDecimal(out _)
                    ?Calculated(new(SqlConstraintOperation.ReplaceNull,nullable,replacement)):null;
            case BinaryExpressionSyntax binary:
                if(binary.IsKind(SyntaxKind.CoalesceExpression)&&TextFormula(binary) is{} text){return text;}
                var operation=binary.Kind() switch{
                    SyntaxKind.AddExpression=>SqlConstraintOperation.Add,
                    SyntaxKind.SubtractExpression=>SqlConstraintOperation.Subtract,
                    SyntaxKind.MultiplyExpression=>SqlConstraintOperation.Multiply,
                    _=>(SqlConstraintOperation?)null
                };
                return operation is{} supported&&Translate(binary.Left) is{} left
                    &&Translate(binary.Right) is{} right?Calculated(new(supported,left,right)):null;
            default:
                return HierarchyLevel(syntax);
        }

        SqlServerConstraintExpression? Translate(ExpressionSyntax expression)=>TranslateFormula(expression,properties,stored,containerType,ansiWidths,rounded,narrowed);
        SqlTypeDescriptor? TypeOf(string column)=>ColumnType(column,properties);
        // SQL が小数の桁を削る計算を覚えておく。C# の側でも同じ桁に丸めていれば、Rounding が外す。
        SqlServerConstraintExpression Calculated(SqlServerConstraintExpression value){
            if(SqlComputedTypes.Rounds(value,TypeOf)){rounded.Add(value);}
            if(SqlComputedTypes.Narrow(value,TypeOf) is not null){narrowed.Add(value);}
            return value;
        }
        // SQL の答えの型と同じ、狭い整数への変換。SQL の式には書かない。
        SqlServerConstraintExpression? Narrowing(CastExpressionSyntax cast){
            var keyword=((cast.Type as NullableTypeSyntax)?.ElementType??cast.Type) as PredefinedTypeSyntax;
            if(keyword is null||Translate(cast.Expression) is not{} value||SqlComputedTypes.Narrow(value,TypeOf)!=keyword.Keyword.ValueText){return null;}
            narrowed.RemoveAll(item=>ReferenceEquals(item,value));
            return value;
        }
        // SQL が自分で行う丸めと同じ丸め。SQL の式には書かない。
        SqlServerConstraintExpression? Rounding(InvocationExpressionSyntax call){
            var arguments=call.ArgumentList.Arguments;
            var fits=Equivalent(call.Expression,"global::Seamless.Database.SqlServer.Functions.SqlArithmetic.Fit")&&arguments.Count==3;
            var rounds=Short(call.Expression) is "Math.Round" or "decimal.Round"&&arguments.Count==3&&Short(arguments[2].Expression)=="MidpointRounding.AwayFromZero";
            if(!fits&&!rounds||arguments[fits?2:1].Expression is not LiteralExpressionSyntax{Token.Value:int scale}||Translate(arguments[0].Expression) is not{} value
                ||SqlComputedTypes.Of(value,TypeOf) is not{Name:"decimal" or "money" or "smallmoney"} type||SqlTypeRules.Shape(type).Scale!=scale
                ||fits&&!(arguments[1].Expression is LiteralExpressionSyntax{Token.Value:int precision}&&precision==SqlTypeRules.Shape(type).Precision)){return null;}
            rounded.RemoveAll(item=>ReferenceEquals(item,value));
            return value;

            static string Short(ExpressionSyntax name)=>name.ToString().Replace("global::","",StringComparison.Ordinal).Replace("System.","",StringComparison.Ordinal);
        }
        static bool Equivalent(ExpressionSyntax expression,string source)=>SyntaxFactory.AreEquivalent(expression,SyntaxFactory.ParseExpression(source));

        SqlServerConstraintExpression? JsonFormula(InvocationExpressionSyntax call){
            const string functions="global::Seamless.Database.SqlServer.Functions.JsonFunctions.";
            if(call.ArgumentList.Arguments is not [{Expression:{} input},{Expression:LiteralExpressionSyntax{Token.Value:string property}}]
                ||TextProperty(input) is not{} column
                ||!SqlServerConstraintExpression.TryJsonPropertyPath("$."+property,out _)){return null;}
            var operation=Equivalent(call.Expression,functions+"ValueProperty")?SqlConstraintOperation.JsonValue
                :Equivalent(call.Expression,functions+"QueryProperty")?SqlConstraintOperation.JsonQuery:(SqlConstraintOperation?)null;
            return operation is{} kind?new(kind,Arguments:[
                new(SqlConstraintOperation.Column,Column:DatabaseNames.Of(column)),
                new(SqlConstraintOperation.String,Literal:"$."+property,Unicode:true)
            ]):null;
        }

        PropertyInfo? StoredProperty(ExpressionSyntax expression){
            var name=expression switch{
                IdentifierNameSyntax identifier=>identifier.Identifier.ValueText,
                MemberAccessExpressionSyntax{Expression:ThisExpressionSyntax,Name:IdentifierNameSyntax identifier}=>identifier.Identifier.ValueText,
                _=>null
            };
            return name is not null&&stored.Contains(name)?properties.SingleOrDefault(property=>property.Name==name):null;
        }

        PropertyInfo? TextProperty(ExpressionSyntax expression)=>
            StoredProperty(expression) is {PropertyType:{} type} text&&type==typeof(string)?text:null;

        SqlServerConstraintExpression? TextFormula(BinaryExpressionSyntax expression){
            const string functions="global::Seamless.Database.SqlServer.Functions.";
            if(expression.Right is not LiteralExpressionSyntax{Token.Value:string fallback}
                ||expression.Left is not InvocationExpressionSyntax{ArgumentList.Arguments:[var first,var second]} concat
                ||!SyntaxFactory.AreEquivalent(concat.Expression,SyntaxFactory.ParseExpression(functions+"SqlArithmetic.Concat"))
                ||first.Expression is not LiteralExpressionSyntax{Token.Value:string prefix}
                ||second.Expression is not InvocationExpressionSyntax conversion){return null;}
            var unicode=SyntaxFactory.AreEquivalent(conversion.Expression,SyntaxFactory.ParseExpression(functions+"ConversionFunctions.IntegerToUnicodeString"));
            SqlServerConstraintExpression operand;
            int width;
            if(unicode&&conversion.ArgumentList.Arguments is [var input,{Expression:LiteralExpressionSyntax{Token.Value:int length}}]
                &&length is >=1 and <=4000&&Translate(input.Expression) is{Operation:SqlConstraintOperation.Column,Column:{} name} column
                &&properties.Any(property=>DatabaseNames.Of(property)==name&&Type.GetTypeCode(Nullable.GetUnderlyingType(property.PropertyType)??property.PropertyType)
                    is TypeCode.Byte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64)){
                width=length;
                operand=new(SqlConstraintOperation.ConvertNVarChar,Left:column,Integer:width);
            }else if(!unicode&&prefix.All(char.IsAscii)&&fallback.All(char.IsAscii)&&BindAnsiScalar(conversion) is{} scalar){
                (operand,width)=scalar;
            }else{return null;}
            if(prefix.Length+width>(unicode?4000:8000)||fallback.Length>prefix.Length+width){return null;}
            return new(SqlConstraintOperation.ReplaceNull,
                new(SqlConstraintOperation.Add,new(SqlConstraintOperation.String,Literal:prefix,Unicode:unicode),operand),
                new(SqlConstraintOperation.String,Literal:fallback,Unicode:unicode));
        }

        (SqlServerConstraintExpression Operand,int Width)? BindAnsiScalar(InvocationExpressionSyntax call){
            if(call.Expression is not MemberAccessExpressionSyntax{Expression:{} owner,Name:IdentifierNameSyntax helper}
                ||call.ArgumentList.Arguments is not [var argument]||Translate(argument.Expression) is not
                    {Operation:SqlConstraintOperation.Column,Column:{} columnName} column){return null;}
            const string helperPrefix="__ImportedScalar_";
            var ownerName=owner.ToString().Replace("@","",StringComparison.Ordinal);
            var helperName=helper.Identifier.ValueText;
            if(!ownerName.StartsWith("global::"+containerType.Namespace+".Extensions.",StringComparison.Ordinal)
                ||!helperName.StartsWith(helperPrefix,StringComparison.Ordinal)
                ||containerType.Assembly.GetType(ownerName[8..]) is not{} extensions){return null;}
            var rowProperty=properties.Single(property=>DatabaseNames.Of(property)==columnName);
            var inputType=Nullable.GetUnderlyingType(rowProperty.PropertyType)??rowProperty.PropertyType;
            var candidates=extensions.GetMethods(BindingFlags.Public|BindingFlags.Static).Where(method=>method.ReturnType==typeof(string)
                &&method.GetParameters() is [var receiver,var parameter]&&ReceiverSchema(receiver.ParameterType) is not null
                &&(Nullable.GetUnderlyingType(parameter.ParameterType)??parameter.ParameterType)==inputType
                &&(helperName==helperPrefix+method.Name||helperName.StartsWith(helperPrefix+method.Name+"_",StringComparison.Ordinal))).Take(2).ToArray();
            if(candidates is not [var function]||ReceiverSchema(function.GetParameters()[0].ParameterType) is not{} schema){return null;}
            var name=DatabaseNames.Of(function);
            var signature=SqlRoutineSignatures.Find(containerType,schema,name);
            if(signature?.ReturnValue is {Storage:SqlColumnStorage.VarChar,Length:>0 and var width}){
                return (new(SqlConstraintOperation.ScalarFunction,FunctionSchema:schema,FunctionName:name,Arguments:[column]),width);
            }
            if(signature is not null||!SqlServerRoutineCompiler.CanInferAnsiResultsFrom(SqlRoutineSignatures.ScalarSqlType(inputType.FullName!))
                ||!ansiWidths.TryGetValue((ownerName[8..],helperName),out var inferredWidth)||inferredWidth is not int length){return null;}
            return (new(SqlConstraintOperation.ScalarFunction,FunctionSchema:schema,FunctionName:name,Arguments:[column]),length);

            string? ReceiverSchema(Type receiver)=>DatabaseNames.ReaderDatabase(receiver)==containerType?DatabaseNames.ReceiverSchema(receiver):null;
        }

        SqlServerConstraintExpression? Column(string name){
            var property=properties.SingleOrDefault(item=>item.Name==name);
            if(property is null||!stored.Contains(name)){return null;}
            var type=Nullable.GetUnderlyingType(property.PropertyType)??property.PropertyType;
            return Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64 or TypeCode.Decimal
                ||SqlServer.Types.FixedDecimal.ReadFormat(type) is not null
                ?new(SqlConstraintOperation.Column,Column:DatabaseNames.Of(property)):null;
        }

        SqlServerConstraintExpression? HierarchyLevel(ExpressionSyntax expression){
            foreach(var property in properties){
                if(!stored.Contains(property.Name)||(Nullable.GetUnderlyingType(property.PropertyType)??property.PropertyType)
                    !=typeof(Microsoft.SqlServer.Types.SqlHierarchyId)){continue;}
                var source="global::Seamless.Database.SqlServer.Functions.SqlHierarchyFunctions.GetLevel(this."+CSharpIdentifier.Normalize(property.Name)+")";
                if(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression(source),expression)){
                    return new(SqlConstraintOperation.HierarchyLevel,Column:DatabaseNames.Of(property));
                }
            }
            return null;
        }
    }

    private static SqlTypeDescriptor? ColumnType(string name,PropertyInfo[] properties){
        var property=properties.Single(item=>DatabaseNames.Of(item)==name);
        var declared=SqlColumnDeclarations.Read(property);
        var type=declared is null?NativeType(property.PropertyType,true):DeclaredType(declared,property.PropertyType,true);
        return type is null?null:NativeTypeSource.Describe(type,"");
    }

    private static (SecondaryIndexCatalog[],SqlAdditionalIndex[]?) ReadSecondaryIndexes(Type row,string table,
        IReadOnlyList<ColumnCatalog> columns,IReadOnlyList<ExportColumn> mapped,SqlAdditionalIndex[] retained){
        var result=new List<SecondaryIndexCatalog>();
        var additional=retained.ToDictionary(static index=>index.Name,StringComparer.Ordinal);
        var rowsNeeded=new HashSet<string>(StringComparer.Ordinal);
        foreach(var rule in SqlTableDeclarations.Indexes(row)){
            var kind=rule.Kind switch{
                TableIndexKind.Nonclustered=>SqlAdditionalIndexKind.Nonclustered,
                TableIndexKind.Clustered=>SqlAdditionalIndexKind.Clustered,
                TableIndexKind.Xml=>SqlAdditionalIndexKind.Xml,
                TableIndexKind.ClusteredColumnstore=>SqlAdditionalIndexKind.ClusteredColumnstore,
                _=>throw InvalidIndex(rule.Name)
            };
            var rowStore=kind is SqlAdditionalIndexKind.Nonclustered or SqlAdditionalIndexKind.Clustered;
            if(string.IsNullOrWhiteSpace(rule.Name)||rule.FillFactor>100||
                (kind==SqlAdditionalIndexKind.Xml)!=(rule.XmlColumn is not null)||
                (!rowStore&&rule.IncludedColumns.Length>0)||
                (rule.SecondaryXmlKind is null)!=(rule.PrimaryXmlIndex is null)||
                (rule.SecondaryXmlKind is not null&&kind!=SqlAdditionalIndexKind.Xml)){
                throw InvalidIndex(rule.Name);
            }
            if(rowStore){rowsNeeded.Add(rule.Name);}
            var xmlKind=rule.SecondaryXmlKind switch{
                null=>(SqlSecondaryXmlIndexKind?)null,
                TableXmlIndexKind.Path=>SqlSecondaryXmlIndexKind.Path,
                TableXmlIndexKind.Value=>SqlSecondaryXmlIndexKind.Value,
                TableXmlIndexKind.Property=>SqlSecondaryXmlIndexKind.Property,
                _=>throw InvalidIndex(rule.Name)
            };
            var included=rule.IncludedColumns.Select(column=>SqlColumn(rule.Name,column)).ToArray();
            var xml=rule.XmlColumn is{} property?SqlColumn(rule.Name,property):null;
            var options=new SqlIndexOptions(rule.FillFactor,rule.PadIndex,rule.IgnoreDuplicateKeys,rule.AllowRowLocks,rule.AllowPageLocks);
            if(!additional.TryAdd(rule.Name,new(rule.Name,null,new(kind,false,[],included,options,xml,xmlKind,rule.PrimaryXmlIndex)))){
                throw InvalidIndex(rule.Name);
            }
        }
        var declarations=new List<(string Name,KeyColumnCatalog Key,int Order,bool IsUnique)>();
        // [索引/宣言] 行型の列に付けた [Index]。名前を書かなければ IX_表_列。
        foreach(var index in DatabaseNames.Indexes(row)){
            var sqlName=mapped.SingleOrDefault(column=>column.PropertyName==index.Column.Name)?.Name;
            var column=columns.SingleOrDefault(column=>column.Name==sqlName);
            var name=index.Name??(sqlName is null?null:DatabaseNames.IndexName(table,sqlName));
            if(string.IsNullOrWhiteSpace(name)||column is null||index.Order<0){
                throw new InvalidDataException($"表 {table} の副索引 {name} の名前または列 {index.Column.Name} が無効です。");
            }
            if(index.UseColumnCollation!=(column.Type.Kind==DatabaseTypeKind.String)){
                throw new InvalidDataException($"表 {table} の副索引 {name} は、文字列列の場合に UseColumnCollation = true を指定してください。");
            }
            declarations.Add((name,new(column.Name,index.IsDescending),index.Order,index.IsUnique));
        }
        foreach(var group in declarations.GroupBy(static index=>index.Name,StringComparer.Ordinal)){
            var parts=group.OrderBy(static index=>index.Order).ToArray();
            var first=parts[0];
            if(!parts.Select(static item=>item.Order).SequenceEqual(Enumerable.Range(0,parts.Length))
                ||parts.Select(static item=>item.Key.Name).Distinct(StringComparer.Ordinal).Count()!=parts.Length
                ||parts.Any(item=>item.IsUnique!=first.IsUnique)){
                throw new InvalidDataException($"表 {table} の副索引 {group.Key} は、重複しない列と 0 から連続する位置、統一した一意性を指定してください。");
            }
            var keys=parts.Select(static item=>item.Key).ToArray();
            var simple=parts.Length==1&&!first.IsUnique&&!first.Key.IsDescending;
            if(simple){result.Add(new(group.Key,first.Key.Name));}
            if(additional.TryGetValue(group.Key,out var original)){
                if(original.Definition is not {Kind:SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.Nonclustered} originalDefinition){
                    throw new InvalidDataException($"表 {table} の副索引 {group.Key} は既存の索引と衝突しています。");
                }
                additional[group.Key]=original with{Name=group.Key,Definition=originalDefinition with{Keys=keys,IsUnique=first.IsUnique}};
                rowsNeeded.Remove(group.Key);
            }else if(!simple){
                additional.Add(group.Key,new(group.Key,null,new(SqlAdditionalIndexKind.Nonclustered,first.IsUnique,keys,[],new(0,false,false,true,true))));
            }
        }
        if(rowsNeeded.Count>0){
            throw new InvalidDataException($"表 {table} の索引 {string.Join("、",rowsNeeded.Order(StringComparer.Ordinal))} に対応する Index 宣言がありません。");
        }
        return (result.ToArray(),additional.Count==0?null:additional.Values.ToArray());

        string SqlColumn(string index,string property)=>mapped.SingleOrDefault(column=>column.PropertyName==property)?.Name
            ??throw new InvalidDataException($"表 {table} の索引 {index} が参照する C# プロパティ {property} がありません。");
        InvalidDataException InvalidIndex(string name)=>new($"表 {table} の索引 {name} の名前、種類、設定が無効です。");
    }

    // C# で書いた表は、スキーマ型の中ならそのスキーマ、Container の直下なら dbo。スキーマは1段だけ(SDB013)。
    private static (string Schema,string Name) SchemaAndName(DatabaseTableDeclaration declaration){
        var schema=DatabaseNames.SchemaOf(declaration);
        return (schema.Length==0?"dbo":schema,DatabaseNames.TableOf(declaration));
    }


    private static DatabaseType DeclaredType(SqlColumnDefinition column,Type clrType,bool nullable){
        var native=NativeType(clrType,nullable);
        return new(native?.Kind??DatabaseTypeKind.Binary,nullable,
            column.MaximumLength<0?null:column.MaximumLength,
            column.Precision<0?null:checked((byte)column.Precision),
            column.Scale<0?null:checked((byte)column.Scale),
            native?.RuntimeType,column.SqlTypeName??(native?.SqlTypeName=="money"&&column.Precision>=0?"decimal":native?.SqlTypeName),column.Collation){
            XmlSchemaCollectionSchema=column.XmlSchemaCollectionSchema,
            XmlSchemaCollectionName=column.XmlSchemaCollectionName,
            IsXmlDocument=column.IsXmlDocument
        };
    }

    // C# の型から、値を変えずに持てる SQL Server の型にする。持てない型は null。
    private static DatabaseType? NativeType(Type type,bool nullable){
        type=Nullable.GetUnderlyingType(type)??type;
        if(type.IsEnum){type=Enum.GetUnderlyingType(type);}
        if(type==typeof(SqlXmlValue)||SchemaXml.Binding(type) is not null){return new(DatabaseTypeKind.Xml,nullable,RuntimeType:type,SqlTypeName:"xml");}
        if(type==typeof(SqlServer.Types.Money)){
            return new(DatabaseTypeKind.Decimal,nullable,8,Precision:19,Scale:4,RuntimeType:type,SqlTypeName:"money");
        }
        if(type==typeof(SqlServer.Types.SmallMoney)){
            return new(DatabaseTypeKind.Decimal,nullable,4,Precision:10,Scale:4,RuntimeType:type,SqlTypeName:"smallmoney");
        }
        if(SqlServer.Types.FixedDecimal.ReadFormat(type) is{} number){
            return new(DatabaseTypeKind.Decimal,nullable,Precision:number.Precision,Scale:number.Scale,RuntimeType:type,SqlTypeName:"decimal");
        }
        if(type.FullName=="Seamless.Database.SqlServer.Types.Bit"){return new(DatabaseTypeKind.Byte,nullable,SqlTypeName:"bit");}
        if(SqlServer.Functions.SqlServerUdtBinary.SqlName(type) is{} name){
            return new(DatabaseTypeKind.Binary,nullable,name=="hierarchyid"?892:null,SqlTypeName:name,RuntimeType:type);
        }
        return Type.GetTypeCode(type) switch{
            TypeCode.Boolean=>new(DatabaseTypeKind.Boolean,nullable,SqlTypeName:"bit"),
            TypeCode.Byte=>new(DatabaseTypeKind.Byte,nullable,SqlTypeName:"tinyint"),
            TypeCode.SByte=>new(DatabaseTypeKind.Int16,nullable,SqlTypeName:"smallint"),
            TypeCode.Int16=>new(DatabaseTypeKind.Int16,nullable,SqlTypeName:"smallint"),
            TypeCode.UInt16=>new(DatabaseTypeKind.Int32,nullable,SqlTypeName:"int"),
            TypeCode.Int32=>new(DatabaseTypeKind.Int32,nullable,SqlTypeName:"int"),
            TypeCode.UInt32=>new(DatabaseTypeKind.Int64,nullable,SqlTypeName:"bigint"),
            TypeCode.Int64=>new(DatabaseTypeKind.Int64,nullable,SqlTypeName:"bigint"),
            TypeCode.UInt64=>new(DatabaseTypeKind.Decimal,nullable,Precision:20,Scale:0,SqlTypeName:"decimal"),
            TypeCode.Single=>new(DatabaseTypeKind.Single,nullable,SqlTypeName:"real"),
            TypeCode.Double=>new(DatabaseTypeKind.Double,nullable,SqlTypeName:"float"),
            TypeCode.Decimal=>new(DatabaseTypeKind.Decimal,nullable,8,Precision:19,Scale:4,SqlTypeName:"money"),
            TypeCode.String=>new(DatabaseTypeKind.String,nullable,SqlTypeName:"nvarchar"),
            TypeCode.Char=>new(DatabaseTypeKind.String,nullable,1,SqlTypeName:"nchar"),
            TypeCode.DateTime=>new(DatabaseTypeKind.DateTime,nullable,Scale:7,SqlTypeName:"datetime2"),
            _ when type==typeof(Guid)=>new(DatabaseTypeKind.Guid,nullable,SqlTypeName:"uniqueidentifier"),
            _ when type==typeof(byte[])=>new(DatabaseTypeKind.Binary,nullable,SqlTypeName:"varbinary"),
            _ when type==typeof(DateOnly)=>new(DatabaseTypeKind.Date,nullable,SqlTypeName:"date"),
            _ when type==typeof(TimeOnly)=>new(DatabaseTypeKind.Time,nullable,Scale:7,SqlTypeName:"time"),
            _ when type==typeof(DateTimeOffset)=>new(DatabaseTypeKind.DateTimeOffset,nullable,Scale:7,SqlTypeName:"datetimeoffset"),
            _ when type==typeof(TimeSpan)=>null,
            _=>null,
        };
    }

    private static IReadOnlyList<JsonElement> ParseFeatures(string? features){
        if(features is null){return [];}
        using var document=JsonDocument.Parse(features);
        return document.RootElement.EnumerateArray().Select(static element=>element.Clone()).ToArray();
    }

    private static IEnumerable<JsonElement> Kind(IReadOnlyList<JsonElement> features,string kind)=>features.Where(feature=>feature.GetProperty("Kind").GetString()==kind);

    private static string? String(JsonElement element,string name)=>element.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    private static bool Boolean(JsonElement element,string name)=>element.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.True;

    // IDENTITY・既定値・計算列は列に付ける。
    private static List<ColumnCatalog> ApplyColumnFeatures(List<ColumnCatalog> columns,IReadOnlyList<JsonElement> features){
        return columns.Select(column=>{
            var result=column;
            foreach(var feature in features){
                if(String(feature,"Name")!=column.Name){continue;}
                switch(feature.GetProperty("Kind").GetString()){
                    case "Identity":
                        result=result with{
                            IsIdentity=true,IdentitySeed=feature.GetProperty("IdentitySeed").GetDecimal(),
                            IdentityIncrement=feature.GetProperty("IdentityIncrement").GetDecimal(),
                            InitialIdentityValue=feature.TryGetProperty("InitialIdentityValue",out var initial)&&initial.ValueKind!=JsonValueKind.Null?initial.GetDecimal():null,
                            IsIdentityNotForReplication=Boolean(feature,"IsIdentityNotForReplication"),
                        };
                        break;
                    case "Default":
                        result=result with{DefaultDefinition=String(feature,"DefaultDefinition"),DefaultConstraintName=String(feature,"DefaultConstraintName"),
                            IsDefaultSystemNamed=Boolean(feature,"IsDefaultSystemNamed"),UsesPublishedDefaultRule=Boolean(feature,"UsesPublishedDefaultRule")};
                        break;
                    case "DefaultExpression":
                        var expression=ReadConstraintExpression(feature);
                        result=result with{DefaultDefinition=expression.ToSql(),DefaultExpression=expression,
                            DefaultConstraintName=String(feature,"DefaultConstraintName"),IsDefaultSystemNamed=Boolean(feature,"IsDefaultSystemNamed"),
                            UsesPublishedDefaultRule=Boolean(feature,"UsesPublishedDefaultRule")};
                        break;
                    case "Computed":
                        result=result with{ComputedDefinition=String(feature,"ComputedDefinition"),IsComputedPersisted=Boolean(feature,"IsComputedPersisted")};
                        break;
                    case "ComputedExpression":
                        var computed=ReadConstraintExpression(feature);
                        result=result with{ComputedDefinition=computed.ToSql(),ComputedExpression=computed,IsComputedPersisted=Boolean(feature,"IsComputedPersisted")};
                        break;
                }
            }
            return result;
        }).ToList();
    }

    private static PrimaryKeyCatalog? PrimaryKey(IReadOnlyList<JsonElement> features){
        foreach(var feature in Kind(features,"PrimaryKey")){
            var definition=feature.GetProperty("Definition");
            byte? indexType=definition.TryGetProperty("IndexType",out var index)&&index.ValueKind==JsonValueKind.Number?index.GetByte():null;
            var compression=definition.TryGetProperty("Compression",out var value)&&value.ValueKind==JsonValueKind.Number
                ?(SqlRowstoreCompression?)value.GetByte():null;
            return new(String(definition,"Name")!,KeyColumns(definition),indexType){
                IsSystemNamed=Boolean(definition,"IsSystemNamed"),Compression=compression
            };
        }
        return null;
    }

    private static IReadOnlyList<KeyColumnCatalog> KeyColumns(JsonElement definition)=>
        definition.GetProperty("Columns").EnumerateArray().Select(static column=>new KeyColumnCatalog(String(column,"Name")!,Boolean(column,"IsDescending"))).ToArray();

    private static IReadOnlyList<UniqueKeyCatalog> UniqueKeys(IReadOnlyList<JsonElement> features)=>
        Kind(features,"UniqueKey").Select(static feature=>feature.GetProperty("Definition")).Select(definition=>new UniqueKeyCatalog(String(definition,"Name")!,KeyColumns(definition)){IsSystemNamed=Boolean(definition,"IsSystemNamed")}).ToArray();

    private static IReadOnlyList<ForeignKeyCatalog> ForeignKeys(IReadOnlyList<JsonElement> features)=>
        Kind(features,"ForeignKey").Select(static feature=>feature.GetProperty("Definition")).Select(definition=>new ForeignKeyCatalog(
            String(definition,"Name")!,String(definition,"ReferencedSchema")!,String(definition,"ReferencedTable")!,
            definition.GetProperty("Columns").EnumerateArray().Select(static pair=>(String(pair,"Column")!,String(pair,"ReferencedColumn")!)).ToArray(),
            String(definition,"DeleteAction")!,String(definition,"UpdateAction")!){
            IsSystemNamed=Boolean(definition,"IsSystemNamed"),IsDisabled=Boolean(definition,"IsDisabled"),IsNotTrusted=Boolean(definition,"IsNotTrusted")
        }).ToArray();

    private static IReadOnlyList<CheckConstraintCatalog> Checks(IReadOnlyList<JsonElement> features)=>
        Kind(features,"Check").Select(static feature=>ReadCheck(feature.GetProperty("Definition"),null))
            .Concat(Kind(features,"AuthoredCheck").Select(static feature=>ReadCheck(feature,null)))
            .Concat(Kind(features,"CheckExpression").Select(static feature=>ReadCheck(feature,ReadConstraintExpression(feature)))).ToArray();

    private static CheckConstraintCatalog ReadCheck(JsonElement definition,SqlServer.SqlServerConstraintExpression? expression)=>
        new(String(definition,"Name")!,expression?.ToSql()??String(definition,"Definition")??string.Empty,Boolean(definition,"IsDisabled")){
            IsSystemNamed=Boolean(definition,"IsSystemNamed"),ParentColumn=String(definition,"ParentColumn"),
            IsNotTrusted=Boolean(definition,"IsNotTrusted"),Expression=expression,UsesPublishedCheckRule=Boolean(definition,"UsesPublishedCheckRule")
        };

    private static SqlServer.SqlServerConstraintExpression ReadConstraintExpression(JsonElement feature)=>
        feature.GetProperty("Expression").Deserialize<SqlServer.SqlServerConstraintExpression>()??throw new InvalidDataException("制約定義の式がありません。");

    private static IReadOnlyList<TriggerCatalog> Triggers(IReadOnlyList<JsonElement> features,IReadOnlyList<TableTriggerRule> rules,
        Type database,string schema,string table){
        var authored=rules.Select(rule=>{
            var body=rule.Body;
            var method=body.Method;
            var name=rule.Name??method.Name;
            if(body.Target is not null||!method.IsStatic||method.DeclaringType?.Assembly!=database.Assembly){
                throw new InvalidDataException($"{schema}.{table}.{name} — トリガーには DB 内の静的メソッドを指定してください。");
            }
            var events=rule.Events.Select(static action=>action switch{
                TableTriggerEvent.Insert=>TriggerActionType.Insert,TableTriggerEvent.Update=>TriggerActionType.Update,
                TableTriggerEvent.Delete=>TriggerActionType.Delete,
                _=>throw new InvalidDataException($"トリガーのイベント {action} は未対応です。")
            }).ToArray();
            if(events.Length==0||events.Distinct().Count()!=events.Length){
                throw new InvalidDataException($"{schema}.{table}.{name} — トリガーのイベントを重複なしで指定してください。");
            }
            var methodPath=method.DeclaringType.FullName!.Replace('+','.')+"."+method.Name;
            var program=new AuthoredSqlTrigger(methodPath,events,rule.NotForReplication)
                .Read(database,name,schema,table,rule.IsInsteadOf);
            return new TriggerCatalog(name,string.Empty,rule.IsInsteadOf,rule.IsDisabled){
                Program=program,UsesAuthoredTriggerBody=true,CompiledBody=body
            };
        });
        var restored=Kind(features,"Trigger").Select(static feature=>feature.GetProperty("Definition")).Select(definition=>{
            var name=String(definition,"Name")!;
            var insteadOf=Boolean(definition,"IsInsteadOf");
            return new TriggerCatalog(name,string.Empty,insteadOf,Boolean(definition,"IsDisabled")){
                Program=definition.TryGetProperty("Program",out var original)?original.Deserialize<SqlServer.SqlServerTriggerProgram>():null,
                UsesPublishedTriggerRule=Boolean(definition,"UsesPublishedTriggerRule")
            };
        });
        if(rules.Count==0){return restored.ToArray();}
        return authored.Concat(restored).OrderBy(static trigger=>trigger.UsesPublishedTriggerRule)
            .ThenBy(static trigger=>trigger.Name,StringComparer.Ordinal).ToArray();
    }
}
