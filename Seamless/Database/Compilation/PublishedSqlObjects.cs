using System.Reflection;
using System.Text.Json;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.Compilation;

// 公開 DLL と同じビルド入力からビューを解析する。旧 DLL の原文属性は対象名の照合にだけ使う。
internal sealed record PublishedSqlObjects(NativeSourceFile[] Files,string[] Defines,bool CheckOverflow=false){
    internal const string GatewayAuthorPath="Manager/Definition.cs";
    internal const string Resource="Seamless.PublishedDatabaseSources.json";
    internal const string SdkDefinesResource="Seamless.PublishedDatabaseDefines.txt";
    internal ResourceDescription AsResource()=>new(Resource,()=>new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(this)),false);

    // 公開世代の型と同じ寿命で意味モデルの抽出結果だけを共有する。
    private sealed class AnalysisCache{internal NativeAnalysisResult? Result;}
    private static readonly ConditionalWeakTable<Type,AnalysisCache> Analyses=new();

    internal static DatabaseCatalog BindTableExpressions(Type database,DatabaseCatalog catalog){
        if(catalog.ImportedSqlDatabaseTriggers is not {Length:>0}&&!catalog.Schemas.SelectMany(static schema=>schema.Tables)
            .Any(static table=>table.Triggers.Count!=0||table.CheckConstraints.Count!=0||table.Columns.Any(static column=>column.DefaultDefinition is not null||column.ComputedDefinition is not null))){
            return catalog;
        }
        var published=SeamlessCatalogReader.Read(database).Catalog;
        return catalog with{
            ImportedSqlDatabaseTriggers=catalog.ImportedSqlDatabaseTriggers?.Select(trigger=>
                published.ImportedSqlDatabaseTriggers?.FirstOrDefault(item=>item.Name==trigger.Name)??trigger with{Program=null}).ToArray(),
            Schemas=catalog.Schemas.Select(schema=>schema with{
            Tables=schema.Tables.Select(table=>{
                var definition=published.Schemas.FirstOrDefault(source=>source.Name==schema.Name)?.Tables.FirstOrDefault(source=>source.Name==table.Name);
                if(definition is null){return table;}
                return table with{
                    Columns=table.Columns.Select(column=>{
                        var authored=definition.Columns.FirstOrDefault(item=>item.Name==column.Name);
                        if(authored?.DefaultExpression is not null){
                            column=column with{DefaultDefinition=authored.DefaultDefinition,DefaultExpression=authored.DefaultExpression,
                                DefaultConstraintName=authored.DefaultConstraintName,IsDefaultSystemNamed=authored.IsDefaultSystemNamed,
                                UsesPublishedDefaultRule=authored.UsesPublishedDefaultRule};
                        }
                        if(authored?.ComputedExpression is not null){
                            column=column with{ComputedDefinition=authored.ComputedDefinition,ComputedExpression=authored.ComputedExpression,
                                IsComputedPersisted=authored.IsComputedPersisted};
                        }
                        return column;
                    }).ToArray(),
                    CheckConstraints=table.CheckConstraints.Select(check=>
                        definition.CheckConstraints.FirstOrDefault(item=>item.Name==check.Name&&item.Expression is not null)??check).ToArray(),
                    Triggers=table.Triggers.Select(trigger=>definition.Triggers.FirstOrDefault(item=>item.Name==trigger.Name)??trigger with{Program=null}).ToArray()
                };
            }).ToArray()
        }).ToArray()};
    }

    internal static NativeAnalysisResult? ReadAnalysis(Type database,CancellationToken cancellationToken){
        var cache=Analyses.GetValue(database,static _=>new());
        lock(cache){
            cancellationToken.ThrowIfCancellationRequested();
            if(cache.Result is not null){return cache.Result;}
            if(ReadSource(database) is not{} source){return null;}
            var snapshot=NativeCompilationSnapshot.Create(database.Assembly.ManifestModule.ModuleVersionId.ToString(),source.Files,defines:source.Defines,checkOverflow:source.CheckOverflow);
            return cache.Result=new NativeDatabaseCompiler().Analyze(snapshot,database.FullName!,cancellationToken);
        }
    }

    internal static PublishedSqlObjects? ReadSource(Type database)=>ReadSource(database,Assembly.GetEntryAssembly());
    internal static PublishedSqlObjects? ReadSource(Type database,Assembly? server){
        using var stream=database.Assembly.GetManifestResourceStream(Resource);
        if(stream is null){return ReadServerSource(database.Assembly.GetName().Name!,server);}
        var source=JsonSerializer.Deserialize<PublishedSqlObjects>(stream)??throw new InvalidDataException("公開 C# ソースが空です。");
        return source with{Defines=ReadDefines(database)??source.Defines};
    }

    /// <summary>IDE でビルドした DB の本文は、その DB を開く Server に埋め込まれている。Schema の DLL は Client にも渡るため、そこには入れない。</summary>
    private static PublishedSqlObjects? ReadServerSource(string name,Assembly? server){
        if(server?.GetManifestResourceInfo("Seamless.DatabaseSourceSettings/"+name) is null){return null;}
        var prefix="Seamless.DatabaseSource/"+name+"/";
        var files=server.GetManifestResourceNames().Where(resource=>resource.StartsWith(prefix,StringComparison.Ordinal))
            .Select(resource=>new NativeSourceFile(resource[prefix.Length..].Replace('\\','/'),Read(resource))).ToArray();
        var settings=Read("Seamless.DatabaseSourceSettings/"+name).Split([';','\r','\n',','],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        return new(files,settings[1..],settings[0].Equals("CheckOverflow=true",StringComparison.OrdinalIgnoreCase));
        string Read(string resource){
            using var reader=new StreamReader(server.GetManifestResourceStream(resource)!);
            return reader.ReadToEnd();
        }
    }

    private static string[]? ReadDefines(Type database){
        using var stream=database.Assembly.GetManifestResourceStream(SdkDefinesResource);
        using var reader=stream is null?null:new StreamReader(stream);
        return reader?.ReadToEnd().Split([';','\r','\n',','],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
    }

    internal static string ViewSignature(Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax property){
        var text=string.Concat(property.DescendantTokens().Select(token=>token.Text.Length+":"+token.Text));
        return Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(text)));
    }

    internal static string RemoveGatewayViews(Type database,string source,IReadOnlyList<NativeViewDependencies> views,CancellationToken cancellationToken){
        var options=new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp14,preprocessorSymbols:ReadDefines(database)??[]);
        var tree=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source,options,cancellationToken:cancellationToken);
        var root=tree.GetRoot(cancellationToken);
        var properties=root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax>().ToArray();
        var removals=new HashSet<SyntaxNode>();
        foreach(var view in views){
            if(view.Declaration is not{} declaration||declaration.PropertyOrdinal>=properties.Length
                ||ViewSignature(properties[declaration.PropertyOrdinal])!=declaration.Sha256){
                throw new InvalidDataException("The published C# declaration does not match "+view.Schema+"."+view.Name+".");
            }
            removals.Add(properties[declaration.PropertyOrdinal]);
        }
        return root.RemoveNodes(removals,SyntaxRemoveOptions.KeepExteriorTrivia|SyntaxRemoveOptions.KeepUnbalancedDirectives)!.ToFullString();
    }

    internal static IReadOnlyList<NativeViewDependencies> ReadGatewayViewDependencies(Type database,CancellationToken cancellationToken)=>
        ReadAnalysis(database,cancellationToken)?.ViewDependencies??[];

    internal static string[]? ReadCalibrationStorageScope(Type database,DatabaseQuery query,CancellationToken cancellationToken){
        var analysis=ReadAnalysis(database,cancellationToken);
        if(analysis is null){return null;}
        var definitions=analysis.Database.Queries.Where(item=>item.Parameters.Length==0&&(item.IsView||item.IsInlineTableFunction)
            &&DatabaseObjectName(item.Schema,item.Name)==query.Name).Take(2).ToArray();
        if(definitions is not [var definition]){return null;}
        var tables=new HashSet<string>(StringComparer.Ordinal);
        if(!ReadQuery(definition.Query)||tables.Count==0){return null;}
        return tables.Order(StringComparer.Ordinal).ToArray();

        bool ReadQuery(NativeQuery source){
            if(source.Table is not{} table||source.RecursiveCte is not null||!source.RecursiveSourceColumns.IsDefault||source.SystemTimeAsOf is not null
                ||!analysis.Database.Tables.Any(item=>item.Schema==table.Schema&&item.Name==table.Name)){return false;}
            tables.Add(DatabaseObjectName(table.Schema,table.Name));
            return source.Stages.All(stage=>stage switch{
                NativeJoin join=>ReadQuery(join.Right)&&join.Keys.All(key=>ReadValue(key.Left)&&ReadValue(key.Right)),
                NativeSetOperation set=>ReadQuery(set.Right),
                NativeSelect select=>select.Columns.All(column=>ReadValue(column.Expression)),
                NativeFilter filter=>ReadValue(filter.Predicate),
                NativeOrder order=>ReadValue(order.Ordering.Expression),
                NativeGroup group=>group.Keys.All(ReadValue),
                NativeAggregate aggregate=>aggregate.Expression is null||ReadValue(aggregate.Expression),
                NativeTake or NativeDistinct=>true,
                _=>false
            });
        }
        bool ReadValue(NativeExpression expression)=>expression switch{
            NativeScalarQuery scalar=>ReadQuery(scalar.Query),
            NativeColumnExpression or NativeConstantExpression or NativeParameterExpression=>true,
            NativeBinaryExpression or NativeUnaryExpression or NativeSqlOperator or NativeSqlConversion or NativeGroupedAggregate or NativeWindowFunction=>Operands(expression).All(ReadValue),
            _=>false
        };
        static string DatabaseObjectName(string schema,string name)=>string.IsNullOrEmpty(schema)?name:schema+"."+name;
    }

    internal static IEnumerable<(string Schema,string Name,string Sql)> ReadGatewayViewSelects(Type database,CancellationToken cancellationToken){
        var analysis=ReadAnalysis(database,cancellationToken);
        if(analysis is null){yield break;}
        foreach(var definition in analysis.Database.Queries){
            if(!definition.IsView||ReadGatewayQueryColumns(definition.Query) is null){continue;}
            string sql;
            try{sql=VendorSqlGenerator.SelectSql(definition.Query);}
            catch(NotSupportedException){continue;}
            yield return (definition.Schema,definition.Name,sql);
        }
    }

    // 比較と結合キーには CLR と SQL の等価性が一致する非NULL整数を使う。
    // 単純に値を返す列は、比較に使えない文字列やNULL許容型も投影できる。
    private static (Dictionary<string,bool> Columns,string[] UniqueKey)? ReadGatewayQueryColumns(NativeQuery query){
        if(query.Table is not{} table||query.SystemTimeAsOf is not null||query.VisibleResultColumns is not null
            ||query.RecursiveCte is not null||query.Singleton is not null||!query.RecursiveSourceColumns.IsDefault){return null;}
        var columns=new Dictionary<string,bool>(StringComparer.Ordinal);
        foreach(var column in table.Columns){
            var integer=column.ClrType is "System.Int16" or "System.Int32" or "System.Int64";
            if(!integer&&column.ClrType is not ("System.String" or "System.Boolean" or "System.Byte" or "System.Decimal" or "System.Guid")){return null;}
            if(!columns.TryAdd(column.Name,integer&&!column.IsNullable)){return null;}
        }
        var uniqueKey=table.PrimaryKey.All(name=>columns.TryGetValue(name,out var comparable)&&comparable)
            ?table.PrimaryKey.ToArray():[];
        foreach(var stage in query.Stages){
            switch(stage){
                case NativeFilter filter when IsIntegerPredicate(filter.Predicate,columns):
                case NativeDistinct when uniqueKey.Length!=0||columns.Values.All(static comparable=>comparable):
                    break;
                case NativeSelect select:
                    var selected=new Dictionary<string,bool>(StringComparer.Ordinal);
                    var projectedNames=new Dictionary<string,string>(StringComparer.Ordinal);
                    foreach(var projection in select.Columns){
                        if(!TryReadProjectedColumn(projection.Expression,columns,out var comparable)
                            ||!selected.TryAdd(projection.Name,comparable)){return null;}
                        if(projection.Expression is NativeColumnExpression column){projectedNames.TryAdd(column.Name,projection.Name);}
                    }
                    uniqueKey=uniqueKey.All(projectedNames.ContainsKey)?uniqueKey.Select(key=>projectedNames[key]).ToArray():[];
                    columns=selected;
                    break;
                case NativeJoin{IsLeft:false,Keys.Length:>0} join when ReadGatewayQueryColumns(join.Right) is{} right
                    &&join.Keys.All(key=>IsIntegerOperand(key.Left,columns)&&IsIntegerOperand(key.Right,right.Columns)):
                    uniqueKey=uniqueKey.Length!=0&&right.UniqueKey.Length!=0
                        ?uniqueKey.Select(key=>"Item1."+key).Concat(right.UniqueKey.Select(key=>"Item2."+key)).ToArray():[];
                    columns=columns.Select(column=>("Item1."+column.Key,column.Value))
                        .Concat(right.Columns.Select(column=>("Item2."+column.Key,column.Value)))
                        .ToDictionary(column=>column.Item1,column=>column.Value,StringComparer.Ordinal);
                    break;
                default:return null;
            }
        }
        return (columns,uniqueKey);
    }

    private static bool TryReadProjectedColumn(NativeExpression expression,Dictionary<string,bool> columns,out bool comparable){
        if(expression is NativeColumnExpression{OuterDepth:0} column){return columns.TryGetValue(column.Name,out comparable);}
        comparable=expression is NativeConstantExpression{Value:short or int or long};
        return comparable;
    }
    private static bool IsIntegerOperand(NativeExpression expression,Dictionary<string,bool> columns)=>
        TryReadProjectedColumn(expression,columns,out var comparable)&&comparable;

    private static bool IsIntegerPredicate(NativeExpression expression,Dictionary<string,bool> columns)=>expression switch{
        NativeBinaryExpression{Operator:"&&" or "||"} binary=>IsIntegerPredicate(binary.Left,columns)&&IsIntegerPredicate(binary.Right,columns),
        NativeBinaryExpression{Operator:"==" or "!=" or "<" or "<=" or ">" or ">="} binary=>IsIntegerOperand(binary.Left,columns)&&IsIntegerOperand(binary.Right,columns),
        NativeUnaryExpression{Operator:"!"} unary=>IsIntegerPredicate(unary.Operand,columns),
        _=>false
    };

    internal static DatabaseCatalog BindAuthoredTableRules(Type database,DatabaseCatalog catalog,CancellationToken cancellationToken){
        var requiredDefaults=(from schema in catalog.Schemas
            from table in schema.Tables
            from column in table.Columns
            where column.UsesPublishedDefaultRule
            select (schema.Name,Table:table.Name,Column:column.Name)).ToHashSet();
        var requiredChecks=(from schema in catalog.Schemas
            from table in schema.Tables
            from check in table.CheckConstraints
            where check.UsesPublishedCheckRule
            select (schema.Name,Table:table.Name,Check:check.Name)).ToHashSet();
        var requiredTriggers=(from schema in catalog.Schemas
            from table in schema.Tables
            from trigger in table.Triggers
            where trigger.UsesPublishedTriggerRule
            select (schema.Name,Table:table.Name,Trigger:trigger.Name)).ToHashSet();
        var bindingKey="Seamless.TableRule."+database.FullName;
        var bindings=database.Assembly.GetCustomAttributesData().Where(attribute=>
            attribute.AttributeType==typeof(global::System.Reflection.AssemblyMetadataAttribute)
            &&attribute.ConstructorArguments[0].Value as string==bindingKey).ToArray();
        if(bindings.Length==0&&requiredDefaults.Count==0&&requiredChecks.Count==0&&requiredTriggers.Count==0){return catalog;}
        var analysis=ReadAnalysis(database,cancellationToken);
        if(analysis is null||analysis.TableRules.Count!=bindings.Length){
            var errorsFromSource=analysis?.Diagnostics.Where(static issue=>issue.Severity==NativeDiagnosticSeverity.CompilationError)
                .Select(static issue=>$"{issue.Code} {issue.Message}").ToArray()??[];
            var resolved=analysis?.TableRules.Count??0;
            throw new InvalidDataException($"{database.Name} — 公開 C# のテーブルルールを {resolved}/{bindings.Length} 件解決しました。現在の定義を再ビルドしてください。\n"
                +string.Join("\n",bindings.Select(binding=>$"{database.Name}.{binding.ConstructorArguments[1].Value}").Concat(errorsFromSource)));
        }
        var errors=new List<string>();
        var triggerTargets=new HashSet<(string Schema,string Name)>();
        foreach(var rule in analysis.TableRules){
            var table=catalog.Schemas.FirstOrDefault(item=>item.Name==rule.Schema)?.Tables.FirstOrDefault(item=>item.Name==rule.Table);
            var site=rule.Location is{} source?$" ({source.Path}:{source.Line}:{source.Column})":"";
            if(rule.Group=="Default"&&rule.Column is{} name){requiredDefaults.Remove((rule.Schema,rule.Table,name));}
            if(rule.Group=="Check"){requiredChecks.Remove((rule.Schema,rule.Table,rule.Name));}
            if(rule.Group=="AfterInsert"||rule.Group.StartsWith("AFTER ",StringComparison.Ordinal)){requiredTriggers.Remove((rule.Schema,rule.Table,rule.Name));}
            if(table is null||rule.Expression is null&&rule.Trigger is null){
                errors.Add($"{database.Name}.{rule.TablePath}.{rule.Name} — {rule.Group} の対象または本体を SQL に変換できません。{site}");
            }else if(rule.Group=="Default"&&table.Columns.SingleOrDefault(column=>column.Name==rule.Column) is not
                ({DefaultDefinition:null,ComputedDefinition:null,IsIdentity:false} or {UsesPublishedDefaultRule:true,ComputedDefinition:null,IsIdentity:false})){
                errors.Add($"{database.Name}.{rule.TablePath}.{rule.Name} — 既定値が対象列の定義と競合しています。{site}");
            }else if(rule.Group=="Check"&&table.CheckConstraints.Any(check=>check.Name.Equals(rule.Name,StringComparison.OrdinalIgnoreCase)
                &&(!check.UsesPublishedCheckRule||check.Name!=rule.Name))){
                errors.Add($"{database.Name}.{rule.TablePath}.{rule.Name} — 同名の CHECK が既にあります。{site}");
            }else if(rule.Trigger is{} trigger){
                var target=trigger.Body[0].Relations![0];
                triggerTargets.Add((target.Schema!,target.Name));
                var destination=catalog.Schemas.FirstOrDefault(schema=>schema.Name==target.Schema)?.Tables.FirstOrDefault(item=>item.Name==target.Name);
                if(destination is null||Key(target.Schema!,destination) is null||destination.Columns.Any(static column=>column.IsIdentity||column.ComputedDefinition is not null)){
                    errors.Add($"{database.Name}.{rule.TablePath}.{rule.Name} — 挿入先の主キーまたは書き込み可能な列を SQL Server で再現できません。{site}");
                }
                if(catalog.Schemas.First(schema=>schema.Name==rule.Schema).Tables
                    .Any(owner=>owner.Triggers.Any(item=>item.Name.Equals(rule.Name,StringComparison.OrdinalIgnoreCase)&&
                        (owner.Name!=rule.Table||!item.UsesPublishedTriggerRule||item.Name!=rule.Name)))
                    ||analysis.TableRules.Count(item=>item.Trigger is not null&&item.Schema==rule.Schema&&item.Name.Equals(rule.Name,StringComparison.OrdinalIgnoreCase))>1){
                    errors.Add($"{database.Name}.{rule.TablePath}.{rule.Name} — スキーマに同名のトリガーがあります。{site}");
                }
            }
        }
        errors.AddRange(requiredDefaults.Select(column=>$"{database.Name}.{column.Name}.{column.Table}.{column.Column} — 公開 C# の既定値宣言がありません。"));
        errors.AddRange(requiredChecks.Select(check=>$"{database.Name}.{check.Name}.{check.Table}.{check.Check} — 公開 C# の CHECK 宣言がありません。"));
        errors.AddRange(requiredTriggers.Select(trigger=>$"{database.Name}.{trigger.Name}.{trigger.Table}.{trigger.Trigger} — 公開 C# の挿入後トリガー宣言がありません。"));
        if(errors.Count>0){throw new InvalidDataException("書き出しに失敗しました。\n"+string.Join("\n",errors));}
        var rules=analysis.TableRules.ToLookup(rule=>(rule.Schema,rule.Table));
        return catalog with{Schemas=catalog.Schemas.Select(schema=>schema with{Tables=schema.Tables.Select(table=>{
            var tableRules=rules[(schema.Name,table.Name)];
            var defaults=tableRules.Where(static rule=>rule.Group=="Default").ToDictionary(static rule=>rule.Column!,StringComparer.Ordinal);
            var checks=tableRules.Where(static rule=>rule.Group=="Check").ToDictionary(static rule=>rule.Name,static rule=>rule.Expression!,StringComparer.Ordinal);
            var originalChecks=table.CheckConstraints.Select(check=>checks.Remove(check.Name,out var expression)
                ?check with{Definition=expression.ToSql(),Expression=expression}:check).ToArray();
            return table with{
                PrimaryKey=triggerTargets.Contains((schema.Name,table.Name))?Key(schema.Name,table):table.PrimaryKey,
                Columns=table.Columns.Select(column=>defaults.TryGetValue(column.Name,out var rule)?column with{
                    DefaultDefinition=rule.Expression!.ToSql(),DefaultExpression=rule.Expression,
                    IsDefaultSystemNamed=!column.UsesPublishedDefaultRule||column.IsDefaultSystemNamed
                }:column).ToArray(),
                CheckConstraints=originalChecks.Concat(checks.Select(static pair=>new CheckConstraintCatalog(pair.Key,pair.Value.ToSql(),false){Expression=pair.Value})).ToArray(),
                Triggers=table.Triggers.Where(static trigger=>!trigger.UsesPublishedTriggerRule).Concat(tableRules.Where(static rule=>rule.Trigger is not null)
                    .Select(rule=>new TriggerCatalog(rule.Name,rule.Trigger!.ToSql(schema.Name,table.Name,rule.Name,false),false,rule.IsDisabled){Program=rule.Trigger})).ToArray()
            };
        }).ToArray()}).ToArray()};

        PrimaryKeyCatalog? Key(string schema,TableCatalog table){
            if(table.PrimaryKey is{} declared){return declared;}
            var native=analysis.Database.Tables.FirstOrDefault(item=>item.Schema==schema&&item.Name==table.Name);
            if(native is null||native.PrimaryKey.IsEmpty||!native.PrimaryKey.All(name=>table.Columns.Any(column=>column.Name==name&&!column.Type.IsNullable))){return null;}
            return new("PK_"+table.Name,native.PrimaryKey.Select(static name=>new KeyColumnCatalog(name,false)).ToArray());
        }
    }

    internal static IReadOnlyList<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> ReadObjects(Type database,DatabaseCatalog catalog,IEnumerable<(string Schema,string Name)> requiredViews,
        IEnumerable<(string Schema,string Name)> routines,CancellationToken cancellationToken,IReadOnlySet<string>? excludedViews=null,ICollection<string>? previewErrors=null,
        SqlVendor vendor=SqlVendor.SqlServer,Func<NativeTypeSource,SqlWriter>? writer=null){
        var required=requiredViews.ToHashSet();
        var errors=new List<string>();
        void Missing(string name,string kind)=>errors.Add($"{name} — {kind}を表す C# 定義がありません。");
        foreach(var trigger in (catalog.ImportedSqlDatabaseTriggers??[]).Where(static trigger=>trigger.Program is null)){Missing(trigger.Name,"DB トリガー");}
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                var prefix=schema.Name+"."+table.Name+".";
                var columns=table.Columns.Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
                foreach(var trigger in table.Triggers.Where(static trigger=>trigger.Program is null)){Missing(prefix+trigger.Name,"トリガー");}
                foreach(var check in table.CheckConstraints.Where(check=>check.Expression?.CanApply(columns,check:true)!=true)){Missing(prefix+check.Name,"CHECK 式");}
                foreach(var index in vendor==SqlVendor.SqlServer?table.AdditionalIndexes??[]:[]){
                    var relation=SqlServer.SqlServerSchemaScript.Quote(schema.Name)+"."+SqlServer.SqlServerSchemaScript.Quote(table.Name);
                    if(SqlServer.SqlServerSchemaScript.AdditionalIndex(relation,table,index).Error is{} error){errors.Add($"{prefix}{index.Name} — {error}");}
                }
                foreach(var column in table.Columns){
                    if(column.ComputedDefinition is not null&&column.ComputedExpression?.CanApplyComputed(columns)!=true){Missing(prefix+column.Name,"計算式");}
                    if(column.DefaultDefinition is not null&&column.DefaultExpression?.CanApply(columns,check:false)!=true){Missing(prefix+column.Name,"既定値の式");}
                }
            }
        }
        var requiredRoutines=routines.Where(item=>excludedViews?.Contains(item.Schema+"."+item.Name)!=true).ToHashSet();
        var objects=new List<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)>();
        var tables=catalog.Schemas.SelectMany(schema=>schema.Tables.Select(table=>(schema.Name,table.Name))).ToHashSet();
        var analysis=ReadAnalysis(database,cancellationToken);
        if(analysis is null){
            errors.Add($"{database.Name} — 公開 DLL に C# の解析用ソースがありません。現在の定義を再ビルドしてください。");
        }else{
            var diagnostics=analysis.Diagnostics.Where(d=>d.Severity!=NativeDiagnosticSeverity.Warning
                &&(d.ObjectName is null||excludedViews?.Contains(d.ObjectName)!=true)).ToArray();
            errors.AddRange(diagnostics.Select(d=>$"{d.ObjectName??database.Name} — {d.Code} {d.Message} ({d.Location?.Path}:{d.Location?.Line}:{d.Location?.Column})"));
            var diagnosed=diagnostics.Select(static diagnostic=>diagnostic.ObjectName).ToHashSet(StringComparer.Ordinal);
            required.RemoveWhere(item=>diagnosed.Contains(item.Schema+"."+item.Name));
            requiredRoutines.RemoveWhere(item=>diagnosed.Contains(item.Schema+"."+item.Name));
            var types=new NativeTypeSource(catalog,analysis.Database);
            var create=writer??(types=>SqlWriter.Create(vendor,types));
            var functions=analysis.Database.ScalarFunctions.ToDictionary(function=>(function.Schema,function.Name));
            var emitted=new HashSet<(string Schema,string Name)>();
            var visiting=new HashSet<(string Schema,string Name)>();
            foreach(var function in analysis.Database.ScalarFunctions){AddScalar(function);}
            void AddScalar(NativeScalarFunction function){
                cancellationToken.ThrowIfCancellationRequested();
                var key=(function.Schema,function.Name);
                if(emitted.Contains(key)||excludedViews?.Contains(key.Schema+"."+key.Name)==true){return;}
                if(!visiting.Add(key)){throw new InvalidDataException($"{key.Schema}.{key.Name} — スカラー関数の依存関係が循環しています。");}
                try{
                    var expressions=function.Statements.Concat(function.Plpgsql?.Statements??[]).SelectMany(StatementExpressions).Append(function.Result).ToArray();
                    RequireTables(expressions.SelectMany(TableDependencies));
                    foreach(var dependency in expressions.SelectMany(ScalarDependencies).Distinct()){
                        if(!functions.TryGetValue(dependency,out var requiredFunction)){
                            throw new NotSupportedException($"参照先のスカラー関数 {dependency.Schema}.{dependency.Name} を復元できません。");
                        }
                        AddScalar(requiredFunction);
                        if(!emitted.Contains(dependency)){throw new NotSupportedException($"参照先のスカラー関数 {dependency.Schema}.{dependency.Name} を復元できません。");}
                    }
                    var sql=create(types);
                    sql.RequireForm(function.Plpgsql);
                    var definition=Definition(function.Schema,function.Name,sql.Scalar(function),function.ExecuteAsOwner);
                    objects.Add((definition,CompatibilityObjectKind.ScalarFunction));
                    emitted.Add(key);
                    requiredRoutines.Remove(key);
                }catch(NotSupportedException error){
                    errors.Add($"{key.Schema}.{key.Name} — {error.Message}");
                    requiredRoutines.Remove(key);
                }
                finally{visiting.Remove(key);}
            }
            foreach(var query in analysis.Database.Queries){
                cancellationToken.ThrowIfCancellationRequested();
                if(excludedViews?.Contains(query.Schema+"."+query.Name)==true){continue;}
                if(!query.IsView&&!query.IsProcedure&&!query.IsInlineTableFunction&&query.TableFunction is null&&query.Plpgsql is null){
                    errors.Add($"{query.Schema}.{query.Name} — C# メソッドの SQL オブジェクト種別と署名を復元できません。");
                    continue;
                }
                try{
                    RequireTables(ReferencedTables(query.Query));
                    if(query.TableFunction is{} function){
                        var statements=function.Statements.SelectMany(ProcedureStatements).ToArray();
                        RequireTables(statements.OfType<NativeTableFunctionInsert>().SelectMany(static insert=>ReferencedTables(insert.Query)));
                        RequireTables(statements.OfType<NativeScalarIf>().SelectMany(static branch=>TableDependencies(branch.Condition)));
                    }
                    if(!query.ProcedureStatements.IsDefault||query.Plpgsql is not null){
                        var statements=(query.ProcedureStatements.IsDefault?[]:query.ProcedureStatements).Concat(query.Plpgsql?.Statements??[]).SelectMany(ProcedureStatements).ToArray();
                        foreach(var parameter in query.Parameters){
                            if(parameter.TableType is{} type){RequireTableType(type,null);}
                        }
                        foreach(var variable in statements.OfType<NativeProcedureTypedWorkTable>()){RequireTableType(variable.Type,variable);}
                        RequireTables(statements.OfType<NativeProcedureInsert>().Select(static item=>(item.Schema,item.Table)));
                        RequireTables(statements.SelectMany(WrittenTables).Concat(statements.SelectMany(OwnExpressions).SelectMany(TableDependencies)));
                        foreach(var call in statements.OfType<NativeProcedureCall>()){
                            if(!analysis.Database.Queries.Any(item=>item.IsProcedure&&item.Schema.Equals(call.Schema,StringComparison.OrdinalIgnoreCase)
                                &&item.Name.Equals(call.Name,StringComparison.OrdinalIgnoreCase))){
                                throw new NotSupportedException($"呼び出し先の手続き {call.Schema}.{call.Name} がありません。");
                            }
                        }
                        foreach(var call in statements.OfType<NativeProcedureExecute>()){
                            RequireProcedure(call.Schema,call.Name);
                        }
                    }
                    if(query.DateDimensionPopulation is{} population){
                        RequireTables([(population.TableSchema,population.Table)]);
                        if(!analysis.Database.Queries.Any(item=>item.Schema==population.FunctionSchema&&item.Name==population.Function
                            &&item.IsInlineTableFunction&&item.Parameters is [{SqlServerType:"date"}])){
                            throw new NotSupportedException($"参照先の日付ディメンション関数 {population.FunctionSchema}.{population.Function} を復元できません。");
                        }
                    }
                    if(query.StagedDimensionMigration is{} migration){
                        RequireTables([("Integration",migration.StagingTable),("Dimension",migration.DimensionTable),
                            ("Integration","Lineage"),("Integration","ETL Cutoff")]);
                    }
                    if(query.StagedFactMigration is{} factMigration){
                        RequireTables((factMigration.Lookups??[]).Where(static item=>item is not null).Select(static item=>("Dimension",item.Table)).Concat([
                            ("Integration",factMigration.StagingTable),("Fact",factMigration.FactTable),("Integration","Lineage"),("Integration","ETL Cutoff")]));
                    }
                    if(query.LineageAllocation is{} lineage){RequireTables([("Integration",lineage.Table)]);}
                    if(query.EtlReseed is{} reseed){
                        RequireTables((reseed.Facts??[]).Select(static table=>("Fact",table))
                            .Concat((reseed.Dimensions??[]).Select(static table=>("Dimension",table)))
                            .Append(("Integration","ETL Cutoff")));
                    }
                    if(query.PartitionedColumnstoreConfiguration is{} partition){
                        RequireTables((partition.Facts??[]).Where(static fact=>fact is not null).Select(static fact=>("Fact",fact.Table)));
                    }
                    if(query.TransactionPartitionMaintenance is{} transactionPartition){
                        RequireTables((transactionPartition.Tables??[]).OfType<SqlServer.SqlServerTransactionPartitionMaintenance.Table>()
                            .Select(static table=>(table.Schema,table.Name)));
                    }
                    if(query.LargeSalePopulation is{} sales){
                        RequireTables((sales.References??[]).Where(static reference=>reference is not null)
                            .Select(static reference=>("Dimension",reference.Table)).Concat([("Fact","Sale"),("Integration","Lineage")]));
                    }
                    if(query.StockLevel is not null){RequireTables([("dbo","district"),("dbo","order_line"),("dbo","stock")]);}
                    if(query.ColumnstoreMaintenance is{} columnstore){
                        RequireTables((columnstore.Nonclustered??[]).Append(columnstore.Clustered)
                            .OfType<SqlServer.SqlServerColumnstoreMaintenance.Index>().Select(static index=>(index.Schema,index.Table)));
                    }
                    if(query.PolicyApplication is{} policyApplication){
                        RequireTables((policyApplication.Policy?.Predicates??[]).OfType<SqlSecurityPredicate>()
                            .Select(static predicate=>(predicate.Schema,predicate.Table)));
                    }
                    if(query.AuditMaintenance?.Apply is{} audit){
                        RequireTables((audit.Reads??[]).OfType<SqlServer.SqlServerAuditMaintenance.ReadAction>()
                            .Select(static read=>(read.Schema,read.Table)));
                    }
                    if(query.FullTextConfiguration is{} fullText){
                        RequireTables((fullText.Indexes??[]).OfType<SqlServer.SqlServerFullTextConfiguration.Index>().Select(static index=>(index.Schema,index.Table))
                            .Concat((fullText.Searches??[]).OfType<SqlServer.SqlServerFullTextConfiguration.Search>()
                                .Where(static search=>search.Procedure is not null)
                                .SelectMany(static search=>search.Procedure.ReferencedTables("Website",search.Name))));
                    }
                    if(query.TemporalDeactivation is{} deactivate){
                        RequireTables((deactivate.Tables??[]).OfType<SqlServer.SqlServerTemporalDeactivation.Table>()
                            .SelectMany(table=>new[]{(table.Schema,table.Name),(table.Schema,table.Name+"_"+deactivate.HistorySuffix)}));
                    }
                    if(query.TransactionalProcedure is{} transactional){
                        if(SqlServer.SqlServerTransactionalProcedure.IsEmployeeAsOf(query.Schema,query.Name)){
                            if(!analysis.Database.Queries.Any(static candidate=>candidate.IsView&&candidate.Schema=="HumanResources"
                                &&candidate.Name=="vEmployeePersonTemporalInfo")){
                                throw new NotSupportedException("時点指定の問い合わせに必要な HumanResources.vEmployeePersonTemporalInfo を復元できません。");
                            }
                        }else{RequireTables(transactional.ReferencedTables(query.Schema,query.Name));}
                        if(SqlServer.SqlServerTransactionalProcedure.IsOrderTrackingAppend(query.Schema,query.Name)){
                            RequireProcedure("dbo","uspLogError");
                        }
                        if(SqlServer.SqlServerTransactionalProcedure.CallsNativeShipInfo(query.Schema,query.Name)
                            &&!analysis.Database.Queries.Any(static candidate=>candidate.IsProcedure&&candidate.TransactionalProcedure is not null
                                &&SqlServer.SqlServerTransactionalProcedure.IsNativeShipInfo(candidate.Schema,candidate.Name))){
                            throw new NotSupportedException("呼び出し先 Sales.usp_UpdateSalesOrderShipInfo_native を復元できません。");
                        }
                        if(SqlServer.SqlServerTransactionalProcedure.IsColdRoomTemperature(query.Schema,query.Name)
                            &&catalog.ImportedSqlAliases?.TableTypes?.Any(static type=>type.Schema=="Website"
                                &&type.Name=="SensorDataList"&&type.Shape is not null)!=true){
                            throw new NotSupportedException("読み取り専用のテーブル値引数に必要な Website.SensorDataList を復元できません。");
                        }
                        if(SqlServer.SqlServerTransactionalProcedure.IsSalesOrderInsert(query.Schema,query.Name)){
                            var tableType=SqlServer.SqlServerTransactionalProcedure.SalesOrderTableType(query.Name=="usp_InsertSalesOrder_inmem");
                            if(catalog.ImportedSqlAliases?.TableTypes?.Any(type=>type.Schema=="Sales"&&type.Name==tableType&&type.Shape is not null)!=true){
                                throw new NotSupportedException($"読み取り専用のテーブル値引数に必要な Sales.{tableType} を復元できません。");
                            }
                        }
                        if(SqlServer.SqlServerTransactionalProcedure.WebsiteOrderSequence(query.Schema,query.Name) is{} sequenceName){
                            foreach(var typeName in SqlServer.SqlServerTransactionalProcedure.WebsiteOrderTableTypes(query.Schema,query.Name)){
                                if(catalog.ImportedSqlAliases?.TableTypes?.Any(type=>type.Schema=="Website"&&type.Name==typeName&&type.Shape is not null)!=true){
                                    throw new NotSupportedException($"読み取り専用のテーブル値引数に必要な Website.{typeName} を復元できません。");
                                }
                            }
                            if(catalog.ImportedSqlSequences?.Any(sequence=>sequence.Schema=="Sequences"&&sequence.Name==sequenceName)!=true){
                                throw new NotSupportedException($"採番に必要な Sequences.{sequenceName} を復元できません。");
                            }
                            if(SqlServer.SqlServerTransactionalProcedure.IsWebsiteOrderInsert(query.Schema,query.Name)
                                &&!analysis.Database.ScalarFunctions.Any(static function=>function.Schema=="Website"&&function.Name=="CalculateCustomerPrice")){
                                throw new NotSupportedException("受注明細の単価に必要な Website.CalculateCustomerPrice を復元できません。");
                            }
                        }
                    }
                    if(query.SequenceMaintenance?.Calls is{} calls){
                        RequireTables(calls.Select(static call=>(call.Schema,call.Table)));
                        if(!analysis.Database.Queries.Any(item=>item.Schema==query.Schema&&item.Name==SqlServer.SqlServerSequenceMaintenance.WorkerName
                            &&item.SequenceMaintenance is{Calls:null})){
                            throw new NotSupportedException("個別の採番補正手続きがありません。");
                        }
                    }
                    if(query.TemporalChanges is{} temporal){
                        RequireTables([(temporal.SourceSchema,temporal.CurrentTable),(temporal.SourceSchema,temporal.HistoryTable),
                            ..(temporal.Joins??[]).Select(static join=>(join.Schema,join.Table)),
                            ..(temporal.RelatedCursors??[]).SelectMany(static cursor=>new[]{(cursor.Schema,cursor.CurrentTable),(cursor.Schema,cursor.HistoryTable)})]);
                    }
                    var kind=query.IsView?CompatibilityObjectKind.View
                        :query.IsInlineTableFunction||query.TableFunction is not null||query is{IsProcedure:false,Plpgsql:not null}?CompatibilityObjectKind.TableFunction:CompatibilityObjectKind.StoredProcedure;
                    var sql=create(types);
                    sql.RequireForm(query.Plpgsql);
                    objects.Add((Definition(query.Schema,query.Name,sql.Object(query,analysis.Database.Queries),query.ExecuteAsOwner),kind));
                    if(query.IsView){required.Remove((query.Schema,query.Name));}
                    else{requiredRoutines.Remove((query.Schema,query.Name));}
                }catch(NotSupportedException error){
                    // 理由はここで出すので、後で「定義がない」とは言わない。
                    errors.Add($"{query.Schema}.{query.Name} — {error.Message}");
                    required.Remove((query.Schema,query.Name));
                    requiredRoutines.Remove((query.Schema,query.Name));
                }
            }
            void RequireTables(IEnumerable<(string Schema,string Name)> references){
                var unavailable=references.Where(item=>!tables.Contains(item)).Distinct().ToArray();
                if(unavailable.Length!=0){
                    throw new NotSupportedException("書き出しに必要な表がありません。 "+string.Join(", ",unavailable.Select(item=>item.Schema+"."+item.Name)));
                }
            }
            // C# に書いてある列とキーが、書き出す表の型と違うと、型の名前だけでは分からない。
            void RequireTableType(NativeTableType type,NativeProcedureTypedWorkTable? variable){
                var found=catalog.ImportedSqlAliases?.TableTypes?.FirstOrDefault(item=>item.Schema==type.Schema&&item.Name==type.Name);
                if(found?.Shape is not{} shape){throw new NotSupportedException($"手続きが使う表の型 {type.Schema}.{type.Name} を復元できません。"+found?.UnsupportedReason);}
                if(SqlServer.SqlServerSchemaScript.TableTypeDifference(shape,catalog.ImportedSqlAliases!.Types,catalog.DefaultCollation,type,variable?.Table as NativeProcedureNumberedWorkTable,
                    variable is not null) is{} difference){
                    throw new NotSupportedException($"表の型 {type.Schema}.{type.Name} の定義が、C# の行の型と違います。 {difference}");
                }
            }
            void RequireProcedure(string schema,string name){
                if(!analysis.Database.Queries.Any(item=>item.IsProcedure&&item.Schema==schema&&item.Name==name
                    &&item.Parameters.All(static parameter=>parameter.DefaultValue is not null))){
                    throw new NotSupportedException($"引数を省略して呼ぶ手続き {schema}.{name} を復元できません。");
                }
            }
        }
        var restoredFunctions=objects.Where(static item=>item.Kind==CompatibilityObjectKind.ScalarFunction)
            .Select(static item=>(item.Definition.Schema,item.Definition.Name)).ToHashSet();
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                var expressions=table.Columns.Where(static column=>column.ComputedExpression is not null)
                    .Select(static column=>(column.Name,Expression:column.ComputedExpression!))
                    .Concat(table.CheckConstraints.Where(static check=>check.Expression is not null)
                        .Select(static check=>(check.Name,Expression:check.Expression!)));
                foreach(var (name,expression) in expressions){
                    foreach(var dependency in expression.ReferencedFunctions().Distinct()){
                        if(!restoredFunctions.Contains(dependency)){
                            errors.Add($"{schema.Name}.{table.Name}.{name} — 参照先のスカラー関数 {dependency.Schema}.{dependency.Name} を公開 C# から復元できません。");
                        }
                    }
                }
            }
        }
        foreach(var policy in catalog.ImportedSqlSecurityPolicies??[]){
            foreach(var predicate in policy.Predicates){
                var actor=$"{policy.Schema}.{policy.Name} ({predicate.Schema}.{predicate.Table})";
                if(predicate.Call is not{} call){Missing(actor,"セキュリティ述語");continue;}
                if(!objects.Any(item=>item.Kind==CompatibilityObjectKind.TableFunction&&item.Definition.Schema==call.Schema&&item.Definition.Name==call.Function)){
                    errors.Add($"{actor} — セキュリティ述語の判定関数 {call.Schema}.{call.Function} を公開 C# から SQL に変換できません。");
                }
            }
        }
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                foreach(var trigger in table.Triggers){
                    CheckTriggerCalls(schema.Name+"."+table.Name+"."+trigger.Name,trigger.Program);
                }
            }
        }
        foreach(var trigger in catalog.ImportedSqlDatabaseTriggers??[]){CheckTriggerCalls(trigger.Name,trigger.Program);}
        void CheckTriggerCalls(string name,SqlServer.SqlServerTriggerProgram? program){
            if(program is null){return;}
            foreach(var (schema,procedure) in program.CalledProcedures().Distinct()){
                if(!objects.Any(item=>item.Kind==CompatibilityObjectKind.StoredProcedure&&item.Definition.Schema==schema&&item.Definition.Name==procedure)
                    ||analysis?.Database.Queries.Any(item=>item.IsProcedure&&item.Schema==schema&&item.Name==procedure
                        &&item.Parameters.All(static parameter=>parameter.DefaultValue is not null))!=true){
                    errors.Add($"{name} — 引数を省略して呼ぶ手続き {schema}.{procedure} を復元できません。");
                }
            }
            foreach(var (schema,function) in program.CalledFunctions().Distinct()){
                if(!restoredFunctions.Contains((schema,function))
                    ||analysis?.Database.ScalarFunctions.Any(item=>item.Schema==schema&&item.Name==function&&item.Parameters.IsEmpty)!=true){
                    errors.Add($"{name} — 引数なしで呼ぶスカラー関数 {schema}.{function} を復元できません。");
                }
            }
        }
        errors.AddRange(required.Select(v=>$"{v.Schema}.{v.Name} — 変換できる公開 C# ビュー定義がありません。"));
        errors.AddRange(requiredRoutines.Select(r=>$"{r.Schema}.{r.Name} — 関数・手続きの署名と本体を C# から SQL に変換できません。"));
        if(errors.Count>0){
            var distinct=errors.Distinct();
            if(previewErrors is null){throw new InvalidDataException("書き出しに失敗しました。\n"+string.Join("\n",distinct));}
            foreach(var message in distinct){previewErrors.Add(message);}
        }
        return objects;
    }

    private static ExportSourceDefinition Definition(string schema,string name,IReadOnlyList<string> statements,bool executeAsOwner){
        var definition=new ExportSourceDefinition(schema,name,statements[0]){Following=[..statements.Skip(1)]};
        if(!executeAsOwner){return definition;}
        return definition with{OwnershipStatement="ALTER AUTHORIZATION ON OBJECT::"+SqlServer.SqlServerSchemaScript.Quote(schema)+"."
            +SqlServer.SqlServerSchemaScript.Quote(name)+" TO [dbo];"};
    }

    private static IEnumerable<NativeExpression> StatementExpressions(NativeScalarStatement statement)=>statement switch{
        NativeScalarDeclare declaration=>[declaration.Initial],
        NativeScalarSet assignment=>[assignment.Value],
        NativeScalarIf conditional=>conditional.WhenTrue.Concat(conditional.WhenFalse).SelectMany(StatementExpressions).Prepend(conditional.Condition),
        NativeScalarSelectAssignment select=>[new NativeScalarQuery(select.Query)],
        _=>statement.OwnExpressions().Concat(statement.InnerStatements().SelectMany(StatementExpressions))
    };

    private static IEnumerable<(string Schema,string Name)> ScalarDependencies(NativeExpression expression){
        if(expression is NativeScalarCall call){yield return (call.Schema,call.Name);}
        if(expression is NativeScalarQuery scalar){
            foreach(var child in QueryExpressions(scalar.Query)){
                foreach(var dependency in ScalarDependencies(child)){yield return dependency;}
            }
        }else{
            foreach(var child in Operands(expression)){
                foreach(var dependency in ScalarDependencies(child)){yield return dependency;}
            }
        }
    }

    private static IEnumerable<NativeExpression> QueryExpressions(NativeQuery query)=>query.Stages.SelectMany<NativeQueryStage,NativeExpression>(static stage=>stage switch{
        NativeJoin join=>QueryExpressions(join.Right).Concat(join.Keys.SelectMany(static key=>new[]{key.Left,key.Right})),
        NativeSetOperation set=>QueryExpressions(set.Right),
        NativeSelect select=>select.Columns.Select(static column=>column.Expression),
        NativeFilter filter=>[filter.Predicate],
        NativeOrder order=>[order.Ordering.Expression],
        NativeGroup group=>group.Keys,
        NativeAggregate{Expression:{} operand}=>[operand],
        _=>[]
    });

    private static IEnumerable<NativeExpression> Operands(NativeExpression expression)=>expression switch{
        NativeScalarCall call=>call.Arguments,
        NativeSqlConversion conversion=>[conversion.Operand],
        NativeSqlOperator operation=>operation.Operands,
        NativeBinaryExpression binary=>[binary.Left,binary.Right],
        NativeUnaryExpression unary=>[unary.Operand],
        NativeGroupedAggregate{Operand:{} operand}=>[operand],
        NativeWindowFunction window=>[..window.Operands,..window.Partition,..window.Order.Select(static key=>key.Expression)],
        _=>[]
    };

    // 行をまとめる計算を含む式か。中に入れ子になった問い合わせの集約は含まない。
    internal static bool HasAggregate(NativeExpression expression)=>expression is NativeGroupedAggregate||Operands(expression).Any(HasAggregate);

    /// <summary>OVER を使う式か。中に入れ子になった問い合わせの OVER は含まない。</summary>
    internal static bool HasWindow(NativeExpression expression)=>expression is NativeWindowFunction||Operands(expression).Any(HasWindow);

    private static IEnumerable<NativeScalarStatement> ProcedureStatements(NativeScalarStatement statement){
        yield return statement;
        var children=statement switch{
            NativeScalarIf branch=>branch.WhenTrue.Concat(branch.WhenFalse),
            NativeProcedureWhile loop=>loop.Body,
            NativeProcedureCatch guarded=>guarded.Body.Concat(guarded.Handler),
            NativeProcedureTry guarded=>guarded.Body.Select(static line=>line.Statement).Concat(guarded.Catch),
            _=>statement.InnerStatements()
        };
        foreach(var child in children.SelectMany(ProcedureStatements)){yield return child;}
    }

    private static IEnumerable<(string Schema,string Name)> WrittenTables(NativeScalarStatement statement)=>statement switch{
        NativeProcedureInsertRows insert=>[(insert.Schema,insert.Table)],
        NativeProcedureUpdate update=>[(update.Schema,update.Table),..update.Output is{} output?WrittenTables(output):[]],
        NativeProcedureDelete delete=>[(delete.Schema,delete.Table)],
        _=>[]
    };
    // 文がじかに持つ式。中に入れ子になった文の式は含まない。
    private static IEnumerable<NativeExpression> OwnExpressions(NativeScalarStatement statement)=>statement switch{
        NativeScalarSet assignment=>[assignment.Value],
        NativeScalarIf branch=>[branch.Condition],
        NativeProcedureWhile loop=>[loop.Condition],
        NativeProcedureExit{Value:{} value}=>[value],
        NativeProcedurePrint print=>[print.Value],
        NativeProcedureResult result=>RowExpressions(result.Rows),
        NativeProcedureAssignment assignment=>RowExpressions(assignment.Rows),
        NativeProcedureInsertRows insert=>insert.Values.SelectMany(static row=>row.Values).Concat(insert.Rows is{} rows?RowExpressions(rows):[]),
        NativeProcedureUpdate update=>update.Values.Concat(update.Predicate is{} filter?[filter]:[]).Concat(update.Reads.Select(static read=>read.Value)).Concat(update.Output is{} output?OwnExpressions(output):[]),
        NativeProcedureDelete{Predicate:{} filter}=>[filter],
        _=>statement.OwnExpressions()
    };
    private static IEnumerable<NativeExpression> RowExpressions(NativeProcedureRows rows)=>rows.Items.Prepend(new NativeScalarQuery(rows.Source));

    private static IEnumerable<(string Schema,string Name)> TableDependencies(NativeExpression expression)=>
        expression is NativeScalarQuery scalar?ReferencedTables(scalar.Query):Operands(expression).SelectMany(TableDependencies);

    /// <summary>問い合わせと、手続きや関数の本体が読み書きする表。</summary>
    internal static IEnumerable<(string Schema,string Name)> TablesUsedBy(NativeQueryDefinition query){
        var statements=(query.ProcedureStatements.IsDefault?[]:query.ProcedureStatements)
            .Concat(query.Plpgsql?.Statements??[]).Concat(query.TableFunction?.Statements??[]).SelectMany(ProcedureStatements).ToArray();
        return ReferencedTables(query.Query)
            .Concat(statements.OfType<NativeTableFunctionInsert>().SelectMany(static insert=>ReferencedTables(insert.Query)))
            .Concat(statements.OfType<NativeProcedureInsert>().Select(static item=>(item.Schema,item.Table)))
            .Concat(statements.OfType<NativeProcedureMerge>().Select(static item=>(item.Schema,item.Table)))
            .Concat(statements.OfType<NativeProcedureTruncate>().Select(static item=>(item.Schema,item.Table)))
            .Concat(statements.SelectMany(WrittenTables))
            .Concat(statements.SelectMany(OwnExpressions).SelectMany(TableDependencies));
    }

    private static IEnumerable<(string Schema,string Name)> ReferencedTables(NativeQuery query){
        if(query.Table is{} source){yield return (source.Schema,source.Name);}
        if(query.RecursiveCte is{} cte){
            foreach(var table in ReferencedTables(cte.Anchor).Concat(ReferencedTables(cte.Step))){yield return table;}
        }
        foreach(var stage in query.Stages){
            IEnumerable<(string Schema,string Name)> references=stage switch{
                NativeJoin join=>ReferencedTables(join.Right).Concat(join.Keys.SelectMany(static key=>TableDependencies(key.Left).Concat(TableDependencies(key.Right)))),
                NativeSetOperation set=>ReferencedTables(set.Right),
                NativeSelect select=>select.Columns.SelectMany(column=>TableDependencies(column.Expression)),
                NativeFilter filter=>TableDependencies(filter.Predicate),
                NativeOrder order=>TableDependencies(order.Ordering.Expression),
                NativeGroup group=>group.Keys.SelectMany(TableDependencies),
                NativeAggregate{Expression:{} operand}=>TableDependencies(operand),
                _=>[]
            };
            foreach(var table in references){yield return table;}
        }

    }
}
