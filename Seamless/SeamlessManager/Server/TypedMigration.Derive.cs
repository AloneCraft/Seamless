using System.Reflection;
using Seamless.Database;
namespace Seamless.Management.Server;
/// <summary>新しい版へ引き継がない表・列と、消える行数。</summary>
internal sealed record DiscardedData(string Table,string? Column,long Rows);
/// <summary>今ある行に入れる値の指定が足りない列。Type は C# での書き方。</summary>
internal sealed record MigrationDraftColumn(string Name,string Type);
/// <summary>まだ Migration のクラスがない表。Source と Target は、今の行と新しい行の型の C# での書き方。</summary>
internal sealed record MigrationDraft(string Table,string Source,string Target,string[] Removed,MigrationDraftColumn[] Columns);
/// <summary>移行コードが足りないので、行を新しい版へ移せない。</summary>
internal sealed class MigrationRequiredException(string message,MigrationDraft[] drafts):ManagementException("MigrationRequired",message){
    internal MigrationDraft[] Drafts{get;}=drafts;
}
internal sealed record DerivedMigration(MigrationDefinition? Definition,DiscardedData[] Discarded);
internal static partial class TypedMigration{
    /// <summary>新旧の定義と Migration のクラスから、表と列の対応を決める。定義にない表と列は削除の指定とみなす。</summary>
    /// <param name="development">開発用 DB では値型と NULL 可の追加列を既定値で埋め、名前の変更と区別できない削除を止める。</param>
    internal static DerivedMigration Derive(DatabaseContainer source,Type after,byte[]? code,bool development){
        var before=source.GetType();
        var previous=DatabaseTableDeclaration.Read(before).ToDictionary(table=>table.Path,StringComparer.Ordinal);
        var next=DatabaseTableDeclaration.Read(after).ToDictionary(table=>table.Path,StringComparer.Ordinal);
        var problems=new List<string>();
        var drafts=new List<MigrationDraft>();
        var context=new MigrationLoadContext(before.Assembly,after.Assembly);
        try{
            var classes=code is null?new Dictionary<string,(string Source,Type Type)>(StringComparer.Ordinal):ReadClasses(context,code,previous,next,problems);
            var pairs=new List<(DatabaseTableDeclaration Before,DatabaseTableDeclaration After,Type? Class)>();
            var consumed=classes.Values.Select(item=>item.Source).ToHashSet(StringComparer.Ordinal);
            var names=RenameRecords.Read(before.Assembly,after.Assembly,previous);
            foreach(var table in next.Values){
                if(classes.TryGetValue(table.Path,out var mapped)){pairs.Add((previous[mapped.Source],table,mapped.Type));continue;}
                var same=previous.Values.SingleOrDefault(item=>names.Tables[item.Path]==table.Path);
                if(same is not null&&consumed.Add(same.Path)){pairs.Add((same,table,null));}
            }
            using var read=source.BeginReadSession();
            var discarded=new List<DiscardedData>();
            var tables=new List<TableMigration>();
            var empty=new List<string>();
            foreach(var pair in pairs){
                if(CountRows(source,pair.Before)==0){
                    if(pair.Before.Path==pair.After.Path){empty.Add(pair.Before.Path);}
                    else{consumed.Remove(pair.Before.Path);}
                    continue;
                }
                var renamed=Fields(pair.Before).Keys.ToDictionary(column=>names.Columns[(pair.Before.Path,column)],StringComparer.Ordinal);
                tables.Add(DerivePair(source,pair.Before,pair.After,pair.Class,renamed,development,before.Assembly,after.Assembly,discarded,problems,drafts));
            }
            var dropped=previous.Values.Where(table=>!consumed.Contains(table.Path)).ToArray();
            foreach(var table in dropped){
                var rows=CountRows(source,table);
                discarded.Add(new(table.Path,null,rows));
                var added=next.Keys.Where(path=>!previous.ContainsKey(path)).ToArray();
                if(development&&rows>0&&added.Length>0){
                    problems.Add("表 "+table.Path+" がなくなり、"+string.Join("、",added)+" が増えています。名前の変更か、削除と追加かを判断できません。");
                }
            }
            if(problems.Count>0){throw new MigrationRequiredException(string.Join(Environment.NewLine,problems),drafts.ToArray());}
            var needed=tables.Where(table=>table.Source!=table.Target||table.Columns.Length>0||table.DroppedColumns.Length>0||table.Method is not null).ToArray();
            // 形が同じ空の表は、行のある表と同じ扱いでよい。形が変わったものだけを作り直す。
            var changed=empty.Where(path=>!SameShape(previous[path],next[path],before.Assembly,after.Assembly)).ToArray();
            if(needed.Length==0&&dropped.Length==0&&changed.Length==0){return new(null,[]);}
            return new(new(1,needed,dropped.Select(table=>table.Path).ToArray()){EmptyTables=changed.Length==0?null:changed},discarded.ToArray());
        }finally{context.Unload();}
    }
    private static TableMigration DerivePair(DatabaseContainer source,DatabaseTableDeclaration before,DatabaseTableDeclaration after,Type? type,
        Dictionary<string,string> sourceNames,bool development,
        Assembly beforeAssembly,Assembly afterAssembly,List<DiscardedData> discarded,List<string> problems,List<MigrationDraft> drafts){
        // 古い列は、名前の変更の記録を当てた後の名前で引く。
        var declared=Fields(before);
        var oldFields=sourceNames.ToDictionary(item=>item.Key,item=>declared[item.Value],StringComparer.Ordinal);
        var newFields=Fields(after);
        var rows=CountRows(source,before);
        var method=type is null?null:FindMethod(type,before,after,newFields,problems);
        var outputs=method?.GetParameters().Skip(1).Select(item=>item.Name!).ToHashSet(StringComparer.Ordinal)??[];
        var missingNames=oldFields.Keys.Where(name=>!newFields.ContainsKey(name)).ToArray();
        var removed=missingNames.Select(name=>sourceNames[name]).ToArray();
        string? RenamedFrom(string name)=>sourceNames.TryGetValue(name,out var old)&&old!=name?old:null;
        var columns=new List<ColumnMigration>();
        var missing=new List<MigrationDraftColumn>();
        var nullability=new NullabilityInfoContext();
        foreach(var field in newFields){
            if(outputs.Contains(field.Key)){columns.Add(new(field.Key,RenamedFrom(field.Key),OutputName(field.Key)));continue;}
            if(oldFields.TryGetValue(field.Key,out var old)){
                var oldType=Nullable.GetUnderlyingType(old.PropertyType)??old.PropertyType;
                var newType=Nullable.GetUnderlyingType(field.Value.PropertyType)??field.Value.PropertyType;
                if(MigrationValueConverter.SameTypeName(oldType,newType,beforeAssembly,afterAssembly)){
                    if(RenamedFrom(field.Key) is{} from){columns.Add(new(field.Key,from));}
                    continue;
                }
                problems.Add("列 "+after.Path+"."+field.Key+" の型が "+DisplayName(old.PropertyType)+" から "+DisplayName(field.Value.PropertyType)+" に変わっています。"+Advice(field.Value,development));
                AddMissing(field.Value);
                continue;
            }
            if(!development){
                problems.Add("列 "+after.Path+"."+field.Key+" が増えています。"+Advice(field.Value,development));
                AddMissing(field.Value);
                continue;
            }
            if(removed.Length>0){
                problems.Add("表 "+after.Path+" の列 "+string.Join("、",removed)+" がなくなり、"+field.Key+" が増えています。名前の変更か、削除と追加かを判断できません。");
                continue;
            }
            if(!field.Value.PropertyType.IsValueType){
                if(!AllowsNull(field.Value,nullability)){problems.Add("列 "+after.Path+"."+field.Key+" は NULL にできないため、保存済みの行に入れる値を決められません。");continue;}
                columns.Add(new(field.Key,null,"default"));
            }
        }
        // 書きかけのクラスがある表は、利用者のコードを変えない。引数の追加は、IDE の MigrationAnalyzer が助ける。
        if(missing.Count>0&&type is null&&!development){
            drafts.Add(new(after.Path,ReaderTypeName(RowType(before),beforeAssembly),ReaderTypeName(RowType(after),null),removed,missing.ToArray()));
        }
        discarded.AddRange(removed.Select(name=>new DiscardedData(before.Path,name,rows)));
        return new(after.Path,before.Path,columns.ToArray(),removed){Method=method is null?null:type!.FullName};
        void AddMissing(PropertyInfo column){
            var name=ReaderTypeName(column.PropertyType,null);
            if(!column.PropertyType.IsValueType&&AllowsNull(column,nullability)){name+="?";}
            missing.Add(new(column.Name,name));
        }
    }
    private static bool SameShape(DatabaseTableDeclaration before,DatabaseTableDeclaration after,Assembly beforeAssembly,Assembly afterAssembly){
        var previous=Fields(before);
        var next=Fields(after);
        return previous.Count==next.Count&&next.All(field=>previous.TryGetValue(field.Key,out var old)&&
            MigrationValueConverter.SameTypeName(old.PropertyType,field.Value.PropertyType,beforeAssembly,afterAssembly));
    }
    private static string Advice(PropertyInfo column,bool development)=>development
        ?"開発用 DB では値の変換を指定できません。"
        :"Migration の引数に out "+DisplayName(column.PropertyType)+" "+column.Name+" を加え、値を代入してください。";
    private static string DisplayName(Type type)=>MigrationSource.Readable(ReaderTypeName(type,null));
    private static string OutputName(string column)=>"m_"+column;
    internal static long CountRows(DatabaseContainer source,DatabaseTableDeclaration table){
        var rows=(System.Collections.IEnumerable)table.GetTable(source);
        long count=0;
        foreach(var _ in rows){count++;}
        return count;
    }
    private static Dictionary<string,(string Source,Type Type)> ReadClasses(MigrationLoadContext context,byte[] code,Dictionary<string,DatabaseTableDeclaration> previous,
        Dictionary<string,DatabaseTableDeclaration> next,List<string> problems){
        var result=new Dictionary<string,(string,Type)>(StringComparer.Ordinal);
        using var image=new MemoryStream(code,false);
        foreach(var type in context.LoadFromStream(image).GetTypes()){
            if(type.BaseType is not{IsGenericType:true} parent||parent.GetGenericTypeDefinition()!=typeof(BaseMigration<,>)){continue;}
            var arguments=parent.GetGenericArguments();
            var sources=previous.Values.Where(table=>RowType(table)==arguments[0]).ToArray();
            var targets=next.Values.Where(table=>RowType(table)==arguments[1]).ToArray();
            if(sources.Length!=1){problems.Add(type.FullName+": 移行元の "+arguments[0].FullName+" は、運用中の DB の表ではありません。previous 別名の型を指定してください。");continue;}
            if(targets.Length!=1){problems.Add(type.FullName+": 移行先の "+arguments[1].FullName+" は、新しい DB の表ではありません。");continue;}
            if(result.ContainsKey(targets[0].Path)||result.Values.Any(item=>item.Item1==sources[0].Path)){
                problems.Add(type.FullName+": 表 "+sources[0].Path+" → "+targets[0].Path+" の対応が、ほかの Migration と重複しています。");
                continue;
            }
            result.Add(targets[0].Path,(sources[0].Path,type));
        }
        return result;
    }
    private static Type RowType(DatabaseTableDeclaration table)=>table.Property.PropertyType.GenericTypeArguments[^1];
    private static MethodInfo? FindMethod(Type type,DatabaseTableDeclaration before,DatabaseTableDeclaration after,Dictionary<string,PropertyInfo> columns,List<string> problems){
        var methods=type.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly).Where(item=>item.Name=="Migration").ToArray();
        if(methods.Length==0){return null;}
        var parameters=methods[0].GetParameters();
        if(methods.Length>1||!methods[0].IsPublic||!methods[0].IsStatic||!type.IsVisible||methods[0].ReturnType!=typeof(void)||parameters.Length<2||
            !parameters[0].IsIn||parameters[0].ParameterType!=RowType(before).MakeByRefType()||parameters.Skip(1).Any(item=>!item.IsOut)){
            problems.Add(type.FullName+": public なクラスに、public static void Migration(in "+RowType(before).Name+" from,out 列の型 列名) を1つだけ書いてください。");
            return null;
        }
        foreach(var parameter in parameters.Skip(1)){
            if(!columns.TryGetValue(parameter.Name!,out var column)){problems.Add(type.FullName+": "+after.Path+" に列 "+parameter.Name+" はありません。");}
            else if(parameter.ParameterType!=column.PropertyType.MakeByRefType()){problems.Add(type.FullName+": out 引数 "+parameter.Name+" の型を "+DisplayName(column.PropertyType)+" にしてください。");}
        }
        return methods[0];
    }
    /// <summary>行ごとに利用者の Migration を呼ぶ文。結果は列ごとの変数に入る。</summary>
    private static void AppendCall(System.Text.StringBuilder code,TablePlan table,Assembly after){
        var fields=Fields(table.After);
        var outputs=table.Outputs;
        foreach(var name in outputs){code.Append(ReaderTypeName(fields[name].PropertyType,after,"next::")).Append(' ').Append(OutputName(name)).Append(';');}
        code.Append("try{global::").Append(string.Join(".",table.Method!.Replace('+','.').Split('.').Select(part=>"@"+part))).Append(".Migration(in row");
        foreach(var name in outputs){code.Append(",@").Append(name).Append(":out ").Append(OutputName(name));}
        var message=Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral("表 "+table.After.Path+" の行を移せません。",true);
        code.Append(");}catch(global::System.Exception error){throw new global::System.InvalidOperationException(").Append(message);
        if(table.Before.Property.PropertyType.GenericTypeArguments.Length==2){code.Append("+\" キー: \"+row.Key");}
        code.Append("+\" 理由: \"+error.Message,error);}");
    }
}
