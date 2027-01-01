using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database;

namespace Seamless.Management.Server;

/// <summary>全表の最終形へ逐次変換し、取引の最終状態で制約を検査する。</summary>
internal static partial class TypedMigration{
    internal sealed record CompiledMigration(byte[] Assembly,byte[] Symbols,string Source);
    // Columns: 行を作るのに要る列の名前(生成した行は作り方の順、手書きの行はコンストラクターの引数の順)。Types・Values は同じ順の列の型と値の式。
    private sealed record TablePlan(DatabaseTableDeclaration Before,DatabaseTableDeclaration After,string[] Columns,Type[] Types,string[] Values,string?[] RequiredValues){
        internal string? Method{get;init;}
        internal string[] Outputs{get;init;}=[];
        internal bool IsOutput(int index)=>this.Method is not null&&this.Outputs.Any(name=>this.Values[index]==OutputName(name));
    }
    private static (TablePlan[] Tables,string[] Changes) Plan(Type? before,Type after,MigrationDefinition? migration){
        if(migration is not null&&migration.Version!=1){throw new ManagementException("Unsupported","未対応の移行定義です。");}
        var previous=new Dictionary<string,DatabaseTableDeclaration>(StringComparer.Ordinal);if(before is not null){previous=DatabaseTableDeclaration.Read(before).ToDictionary(table=>table.Path,StringComparer.Ordinal);}
        var next=DatabaseTableDeclaration.Read(after).ToDictionary(table=>table.Path,StringComparer.Ordinal);
        var mappings=migration?.Tables??[];var dropped=migration?.DroppedTables??[];
        if(mappings.Select(item=>item.Target).Distinct().Count()!=mappings.Length||mappings.Select(item=>item.Source).Distinct().Count()!=mappings.Length||dropped.Distinct().Count()!=dropped.Length){throw new ManagementException("MigrationRequired","表の移行指定が重複しています。");}
        var missingSources=mappings.Select(item=>item.Source).Concat(dropped).Where(name=>!previous.ContainsKey(name)).Distinct();
        var missingTargets=mappings.Select(item=>item.Target).Where(name=>!next.ContainsKey(name));
        var missing=missingSources.Select(name=>"公開版: "+name).Concat(missingTargets.Select(name=>"下書き: "+name)).ToArray();
        if(missing.Length>0){throw new ManagementException("MigrationRequired","表の移行指定に存在しない表があります。 "+string.Join(" / ",missing));}
        var consumed=new HashSet<string>(StringComparer.Ordinal);var plans=new List<TablePlan>();var changes=new List<string>();
        foreach(var table in next.Values){
            var mapping=mappings.SingleOrDefault(item=>item.Target==table.Path);var source=mapping?.Source??table.Path;
            if(!previous.TryGetValue(source,out var old)){continue;}
            if(mapping is null&&migration?.EmptyTables?.Contains(source)==true){consumed.Add(source);changes.Add("空の表を作り直す: "+source);continue;}
            if(!consumed.Add(source)||dropped.Contains(source)){throw new ManagementException("MigrationRequired","表の移行元または削除指定が競合しています: "+source);}
            if(source!=table.Path){changes.Add("表の名前を変更: "+source+" → "+table.Path);}
            var oldFields=Fields(old);var newFields=Fields(table);var columns=mapping?.Columns??[];var removed=mapping?.DroppedColumns??[];
            if(columns.Select(item=>item.Target).Distinct().Count()!=columns.Length||columns.Any(item=>!newFields.ContainsKey(item.Target))||removed.Any(name=>!oldFields.ContainsKey(name))){throw new ManagementException("MigrationRequired","列の移行指定が不正です: "+table.Path);}
            var used=new HashSet<string>(StringComparer.Ordinal);var values=new Dictionary<string,string>(StringComparer.Ordinal);
            var required=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var nullability=new NullabilityInfoContext();
            foreach(var field in newFields){
                var column=columns.SingleOrDefault(item=>item.Target==field.Key);var from=column?.Source??field.Key;
                if(column?.Expression is{} expression){
                    var syntax=SyntaxFactory.ParseExpression(expression);if(syntax.ContainsDiagnostics||syntax.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(node=>node.Identifier.ValueText is "before" or "after" or "source" or "target" or "cancellation" or "checkpoint" or "snapshot")){throw new ManagementException("MigrationRequired","値の変換式が不正です: "+table.Path+"."+field.Key);}
                    if(!AllowsNull(field.Value,nullability)){required.Add(field.Key,NullError(table,field.Value));}
                    values.Add(field.Key,expression);if(column.Source is not null){if(!oldFields.ContainsKey(column.Source)){throw new ManagementException("MigrationRequired","変換元の列がありません: "+column.Source);}used.Add(column.Source);}else if(oldFields.ContainsKey(field.Key)){used.Add(field.Key);}
                    changes.Add("値を変換: "+table.Path+"."+field.Key);continue;
                }
                if(oldFields.TryGetValue(from,out var oldField)){
                    var oldType=Nullable.GetUnderlyingType(oldField.PropertyType)??oldField.PropertyType;
                    var newType=Nullable.GetUnderlyingType(field.Value.PropertyType)??field.Value.PropertyType;
                    if(!MigrationValueConverter.SameTypeName(oldType,newType,before!.Assembly,after.Assembly)){throw new ManagementException("MigrationRequired","列の型変更には明示的な変換式が必要です: "+table.Path+"."+field.Key);}
                    var value="row.@"+from;
                    var wasNullable=AllowsNull(oldField,nullability);
                    var allowsNull=AllowsNull(field.Value,nullability);
                    if(wasNullable&&!allowsNull){
                        value="("+value+NullCheck(NullError(table,field.Value))+")";
                    }
                    if(wasNullable!=allowsNull){changes.Add("NULL許容を変更: "+table.Path+"."+field.Key);}
                    used.Add(from);values.Add(field.Key,value);if(from!=field.Key){changes.Add("列の名前を変更: "+table.Path+"."+from+" → "+field.Key);}continue;
                }
                if(!field.Value.PropertyType.IsValueType){throw new ManagementException("MigrationRequired","追加列の初期値を指定してください: "+table.Path+"."+field.Key);}
                values.Add(field.Key,"default");changes.Add("列を追加: "+table.Path+"."+field.Key+"（既存行は既定値）");
            }
            foreach(var field in oldFields.Keys.Where(name=>!used.Contains(name))){if(!removed.Contains(field)){throw new ManagementException("MigrationRequired","列の削除または名前変更を明示してください: "+source+"."+field);}changes.Add("データを削除: "+source+"."+field);}
            if(removed.Any(used.Contains)){throw new ManagementException("MigrationRequired","使用中の列を削除指定しています: "+source);}
            AddConstraintChanges(changes,table.Path,Constraints(old),Constraints(table));
            // [行の作り方] 生成した行は生成コンストラクターの列名の一覧に従う(キーの型を先に作る)。手書きの行は引数の最も多いコンストラクター。
            var rowType=table.Property.PropertyType.GenericTypeArguments[^1];string[] members;Type[] types;
            if(GeneratedRecordShape.TryCreate(rowType) is{} shape){members=shape.Columns.ToArray();types=members.Select(name=>newFields.TryGetValue(name,out var property)?property.PropertyType:throw new ManagementException("MigrationRequired","行コンストラクターと列の対応を指定してください: "+table.Path)).ToArray();}
            else{
                var parameters=(rowType.GetConstructors().OrderByDescending(item=>item.GetParameters().Length).FirstOrDefault()??throw new ManagementException("MigrationRequired","公開された行コンストラクターが必要です。")).GetParameters();
                members=parameters.Select(parameter=>parameter.Name??"").ToArray();types=parameters.Select(parameter=>parameter.ParameterType).ToArray();
            }
            if(members.Any(name=>!values.Keys.Any(field=>field.Equals(name,StringComparison.OrdinalIgnoreCase)))){throw new ManagementException("MigrationRequired","行コンストラクターと列の対応を指定してください: "+table.Path);}
            var arguments=members.Select(name=>values.Single(pair=>pair.Key.Equals(name,StringComparison.OrdinalIgnoreCase)).Value).ToArray();
            plans.Add(new(old,table,members,types,arguments,members.Select(name=>required.GetValueOrDefault(name)).ToArray()){
                Method=mapping?.Method,Outputs=mapping?.Method is null?[]:columns.Where(item=>item.Expression==OutputName(item.Target)).Select(item=>item.Target).ToArray()
            });
        }
        foreach(var table in previous.Keys.Where(name=>!consumed.Contains(name))){if(!dropped.Contains(table)){throw new ManagementException("MigrationRequired","表の削除または名前変更を明示してください: "+table);}changes.Add("表のデータを削除: "+table);}
        return(plans.ToArray(),changes.ToArray());
    }
    // 制約が増えると、今の行が合わずに移行が止まることがある。確認できるように、行の形とは別に示す。
    private static string[] Constraints(DatabaseTableDeclaration table){
        var row=table.Property.PropertyType.GenericTypeArguments[^1];
        static string Names(IEnumerable<PropertyInfo> columns)=>string.Join(",",columns.Select(DatabaseNames.Of));
        static string Column(Type owner,string name)=>DatabaseNames.Of(owner.GetProperty(name)??throw new ManagementException("Validation",$"外部キーの列がありません: {owner.FullName}.{name}"));
        var rules=SqlTableDeclarations.ForeignKeys(row);
        var keys=DatabaseNames.ForeignKeys(row).Where(key=>!rules.Any(rule=>rule.IsSameReference(key)))
            .Select(key=>"外部キー: "+Names(key.Columns)+" → "+DatabaseNames.Of(key.Referenced)+"("+Names(key.ReferencedColumns)+")")
            .Concat(rules.Select(rule=>{
                var text="外部キー: "+string.Join(",",rule.Columns.Select(pair=>Column(row,pair.Column)))+" → "+DatabaseNames.Of(rule.ReferencedRow)+
                    "("+string.Join(",",rule.Columns.Select(pair=>Column(rule.ReferencedRow,pair.ReferencedColumn)))+")";
                if(rule.IsDisabled){text+=" 無効";}
                else if(rule.IsNotTrusted){text+=" 今ある行は未検証";}
                return text;
            }));
        var indexes=DatabaseNames.Indexes(row).GroupBy(index=>index.Name??DatabaseNames.Of(index.Column),StringComparer.Ordinal).Select(group=>{
            var kind="索引: ";
            if(group.Any(index=>index.IsUnique)){kind="重複を許さない索引: ";}
            return kind+string.Join(",",group.OrderBy(index=>index.Order).Select(index=>{
                var name=DatabaseNames.Of(index.Column);
                if(index.IsDescending){name+=" 降順";}
                return name;
            }));
        });
        return keys.Concat(indexes).ToArray();
    }
    private static void AddConstraintChanges(List<string> changes,string table,string[] before,string[] after){
        changes.AddRange(before.Except(after,StringComparer.Ordinal).Select(item=>"制約を削除: "+table+" "+item));
        changes.AddRange(after.Except(before,StringComparer.Ordinal).Select(item=>"制約を追加: "+table+" "+item));
    }
    internal static string[] Describe(Type? before,Type after,MigrationDefinition? migration=null)=>Plan(before,after,migration).Changes;
    private static string NullError(DatabaseTableDeclaration table,PropertyInfo property){
        // [名前] SQL の名前(スキーマ型・表のプロパティ・列の識別子。違うときは SqlName)で知らせる。
        var schema=DatabaseNames.SchemaOf(table);
        var tableName=schema.Length==0?DatabaseNames.TableOf(table):schema+"."+DatabaseNames.TableOf(table);
        var columnName=DatabaseNames.Of(property);
        return SymbolDisplay.FormatLiteral("NULL が残っているため公開できません: "+tableName+"."+columnName,true);
    }
    private static string NullCheck(string message)=>" ?? throw new global::System.InvalidOperationException("+message+")";

    private static string CheckedExpression(string expression,Type type,string message,Assembly assembly,string alias){
        var name=ReaderTypeName(type,assembly,alias);
        var syntax=SyntaxFactory.ParseExpression(expression);
        if(syntax.IsKind(SyntaxKind.DefaultLiteralExpression)){expression="default("+name+")";}
        else if(syntax is ImplicitObjectCreationExpressionSyntax creation){
            expression="new "+name+creation.ArgumentList.ToFullString()+creation.Initializer?.ToFullString();
        }
        if(type.IsValueType){name="global::System.Nullable<"+name+">";}
        return "(("+name+")("+expression+")"+NullCheck(message)+")";
    }
    private static bool AllowsNull(PropertyInfo property,NullabilityInfoContext context)=>
        Nullable.GetUnderlyingType(property.PropertyType) is not null
        ||!property.PropertyType.IsValueType&&context.Create(property).ReadState!=NullabilityState.NotNull;
    // 生成した行の Key(キーの型そのもの)は列ではない。
    internal static Dictionary<string,PropertyInfo> Fields(DatabaseTableDeclaration table){
        var rowType=table.Property.PropertyType.GenericTypeArguments[^1];
        return rowType.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(field=>field.GetIndexParameters().Length==0&&!(field.Name=="Key"&&GeneratedRecordShape.IsDeclaredRecord(rowType))).ToDictionary(field=>field.Name,StringComparer.Ordinal);
    }
    // 移行先の行を作る式。生成した行はキーの型を先に作る(TablePlan.Columns はキーの列が先)。
    private static string NewRow(TablePlan table,Assembly after){
        var rowType=table.After.Property.PropertyType.GenericTypeArguments[^1];
        var values=table.Values.Select((value,index)=>table.RequiredValues[index] is{} message
            ?CheckedExpression(value,table.Types[index],message,after,"next::"):value).ToArray();
        if(GeneratedRecordShape.TryCreate(rowType) is not{IsKeyed:true} shape){return "new next::"+TypeName(rowType)+"("+string.Join(",",values)+")";}
        var keys=shape.KeyColumns.Count();var keyType=rowType.GetProperty("Key")!.PropertyType;
        return "new next::"+TypeName(rowType)+"(new next::"+TypeName(keyType)+"("+string.Join(",",values.Take(keys))+")"+string.Concat(values.Skip(keys).Select(value=>","+value))+")";
    }
    internal static CompiledMigration Compile(Type before,Type after,byte[] beforeBytes,byte[] afterBytes,MigrationDefinition? migration,CapturedSourceBuild? beforeBuild=null,byte[]? code=null){
        var plan=Plan(before,after,migration);
        if(UseValueBridge(before,after,plan.Tables)){return CompileReader(before,after,beforeBytes,plan.Tables,beforeBuild,afterBytes,code);}
        var source=new StringBuilder("extern alias previous;extern alias next;public static class Migration{");
        for(var index=0;index<plan.Tables.Length;index++){
            var table=plan.Tables[index];var rowType=table.After.Property.PropertyType.GenericTypeArguments[^1];
            source.Append("public static global::System.Collections.Generic.IEnumerable<next::").Append(TypeName(rowType)).Append("> Read").Append(index)
                .Append("(object source,global::System.Threading.CancellationToken cancellation){var before=(previous::").Append(TypeName(before)).Append(")source;foreach(var row in before.")
                .Append(Access(table.Before.Path)).Append("){cancellation.ThrowIfCancellationRequested();yield return ").Append(NewRow(table,after.Assembly)).Append(";}}");
        }
        source.Append('}');var references=SourceEditor.PlatformReferences().ToList();references.Add(MetadataReference.CreateFromImage(beforeBytes,new MetadataReferenceProperties(aliases:["previous"])));references.Add(MetadataReference.CreateFromImage(afterBytes,new MetadataReferenceProperties(aliases:["next"])));
        return Emit(source,references);
    }
    private static CompiledMigration Emit(StringBuilder code,IEnumerable<MetadataReference> references){
        var source=SyntaxFactory.ParseCompilationUnit(code.ToString()).NormalizeWhitespace(eol:"\n").ToFullString();var sourceText=Microsoft.CodeAnalysis.Text.SourceText.From(source,Encoding.UTF8);
        var tree=CSharpSyntaxTree.ParseText(sourceText,path:"Migration.g.cs");var compilation=CSharpCompilation.Create("Seamless.Migration_"+Guid.NewGuid().ToString("N"),[tree],references,new(OutputKind.DynamicallyLinkedLibrary,optimizationLevel:OptimizationLevel.Debug));
        var policy=RuntimeCompiler.ValidatePolicy(compilation,[tree]);if(policy.Length>0){throw new ManagementException("ManagementCodePolicy",string.Join("\n",policy.Select(item=>item.Message)));}
        using var pe=new MemoryStream();using var pdb=new MemoryStream();var result=compilation.Emit(pe,pdb,options:new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat:Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb),embeddedTexts:[EmbeddedText.FromSource(tree.FilePath,sourceText)]);if(!result.Success){throw new ManagementException("MigrationRequired",string.Join("\n",result.Diagnostics.Where(item=>item.Severity==DiagnosticSeverity.Error).Select(item=>item.GetMessage())));}return new(pe.ToArray(),pdb.ToArray(),source);
    }
    internal static void Copy(DatabaseInstance before,DatabaseInstance after,CancellationToken cancellation,MigrationDefinition? migration=null,Action<string,long>? checkpoint=null,Action<string>? sourceGenerated=null,byte[]? code=null){
        var bytes=Compile(before.Database.GetType(),after.Database.GetType(),before.Compiled.AssemblyBytes,after.Compiled.AssemblyBytes,migration,before.Compiled.ImportedBuild,code);var context=new MigrationLoadContext(before.Assembly,after.Assembly,code);
        sourceGenerated?.Invoke(bytes.Source);
        try{using var pe=new MemoryStream(bytes.Assembly);using var pdb=new MemoryStream(bytes.Symbols);var assembly=context.LoadFromStream(pe,pdb);
            Action<object,object,CancellationToken,Action<string,long>?,DatabaseContainer.UnpublishedSnapshotBuilder?> copy;
            var tables=Plan(before.Database.GetType(),after.Database.GetType(),migration).Tables;
            if(UseValueBridge(before.Database.GetType(),after.Database.GetType(),tables)){copy=CreateSharedCopy(assembly,before,after,tables);}
            else{copy=CreateCompiledCopy(assembly,before,after,tables);}
            using var read=before.Database.BeginReadSession(cancellation);
            if(after.Database.Options.RecordSerialization==DatabaseRecordSerialization.CanonicalV1){
                using var snapshot=after.Database.BeginUnpublishedSnapshot();checkpoint?.Invoke("BeforeCopy",0);copy(before.Database,after.Database,cancellation,checkpoint,snapshot);checkpoint?.Invoke("BeforeConstraints",0);cancellation.ThrowIfCancellationRequested();snapshot.Complete();checkpoint?.Invoke("AfterConstraints",0);cancellation.ThrowIfCancellationRequested();
            }else{
                using var write=after.Database.BeginTransaction(cancellation);checkpoint?.Invoke("BeforeCopy",0);copy(before.Database,after.Database,cancellation,checkpoint,null);checkpoint?.Invoke("BeforeConstraints",0);after.Database.ValidateRelations();checkpoint?.Invoke("AfterConstraints",0);cancellation.ThrowIfCancellationRequested();write.Commit();
            }
        }finally{context.Unload();}
    }
    private static string Access(string path)=>string.Join(".",path.Split('.').Select(name=>"@"+name));
    private static string TypeName(Type type){if(type.IsGenericType){throw new ManagementException("MigrationRequired","ジェネリックなDB・行型の移行には明示的な変換が必要です。");}return (type.FullName??throw new ManagementException("Validation","型名がありません。")).Replace('+','.');}
}
