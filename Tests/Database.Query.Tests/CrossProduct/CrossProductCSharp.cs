using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

/// <summary>保存してある C# を組み立て、試験用の行を入れたメモリ上の DB で、ビュー・関数・読むだけの手続きを動かす。SQL Server は要らない。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
internal sealed class CrossProductCSharp:IDisposable{
    private readonly AssemblyLoadContext context=new(nameof(CrossProductCSharp),isCollectible:true);
    private readonly Assembly assembly;
    private readonly DatabaseContainer database;
    private IDisposable? read;
    internal CrossProductCSharp(IReadOnlyList<GeneratedSourceFile> files,CrossTable[] tables){
        const string name=CrossProductFiles.DatabaseName;
        // 組み立てに要るのはファイルだけ。表の一覧は、行を入れるときに使う。
        var bindings=tables.Select(static table=>new GeneratedTableBinding("dbo."+table.Name,"dbo",table.Name,[])).ToArray();
        this.assembly=TranslatedViewImport.Compile(this.context,new(name,name,"",files,bindings));
        this.DatabaseType=this.assembly.GetType(name+"."+GeneratedDatabase.ContainerClassName,true)!;
        this.database=(DatabaseContainer)Activator.CreateInstance(this.DatabaseType,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
        _=GeneratedDatabaseLoader.Load(this.database,bindings,new Rows(tables));
    }
    internal Type DatabaseType{get;}
    /// <summary>行の入った DB。答えを読み始めると、ほかの読み取りは始められない。</summary>
    internal DatabaseContainer Database=>this.database;
    private IDisposable Read=>this.read??=(IDisposable)CompiledFixtureCall.Bind(this.DatabaseType.GetMethod("BeginRead")!,false).Invoke(this.database,[CancellationToken.None])!;

    /// <summary>答えを返す。書く手続きなど、ゲートウェイが無いと動かない物は null。</summary>
    internal CrossAnswer? Ask(CrossCase item,Dictionary<string,string?>? arguments){
        var owner=this.assembly.GetType($"{CrossProductFiles.DatabaseName}.{(item.Kind=="procedure"?"Procedures":"Extensions")}.dbo",true)!;
        var method=owner.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(method=>method.Name==(item.Kind=="view"?"get_":"")+item.Name);
        var parameters=method.GetParameters();
        if(item.Kind=="procedure"&&(!IsResult(method.ReturnType)||parameters.Length!=1+(arguments?.Count??0))){return null;}
        var schema=this.Read.GetType().GetProperty("dbo")!.GetValue(this.Read);
        // 引数を宣言の長さへ直すのは、呼ぶ側の仕事。
        var declared=SqlRoutineSignatures.Find(this.DatabaseType,"dbo",item.Name)?.Parameters;
        object?[] values=[schema,..parameters.Skip(1).Select((parameter,index)=>{
            var text=arguments!.Single(argument=>argument.Key.Equals(parameter.Name,StringComparison.OrdinalIgnoreCase)).Value;
            if(parameter.ParameterType==typeof(string)&&declared?[index].Length is>0 and var length){text=ConversionFunctions.TruncateUnicode(text,length);}
            return Value(text,parameter.ParameterType);
        })];
        try{
            var result=CompiledFixtureCall.Bind(method,false).Invoke(null,values);
            if(result is not null&&IsResult(result.GetType())){return new([Written(result)],Returned:"0");}
            if(method.ReturnType.IsGenericType&&result is IEnumerable rows){
                var properties=method.ReturnType.GenericTypeArguments[0].GetProperties().Where(static property=>property.Name!="EqualityContract").ToArray();
                return new([new([..properties.Select(static property=>Column(DatabaseNames.Of(property),property.PropertyType))],false,
                    [..SqlProjection.ReadSqlRows(rows).Cast<object>().Select(row=>Texts(properties.Select(property=>property.GetValue(row))))])]);
            }
            return new(ValueType:Neutral(method.ReturnType),Value:Texts([result])[0]);
        }catch(Exception error) when(Number(error) is not null){
            return new(Error:new(CrossProductServer.ErrorKind(Number(error)!.Value,error.Message),Number(error)!.Value));
        }
    }
    /// <summary>結果を実行の窓口へ書く、引数の無い手続きを動かす。書いた結果だけを受け取り、表を書く手続きには使えない。</summary>
    internal CrossAnswer AskWritten(string name){
        var method=this.assembly.GetType(CrossProductFiles.DatabaseName+".Procedures.dbo",true)!.GetMethod(name)!;
        var writer=DispatchProxy.Create<IProcedureExecution,ResultWriter>();
        using var scope=new global::Seamless.Execution.ExecutionScope();
        ((ResultWriter)(object)writer).Scope=scope;
        _=CompiledFixtureCall.Bind(method,false).Invoke(null,[this.Read.GetType().GetProperty("dbo")!.GetValue(this.Read),writer]);
        return new([..((ResultWriter)(object)writer).Results]);
    }
    internal class ResultWriter:DispatchProxy{
        internal List<CrossResult> Results{get;}=[];
        internal global::Seamless.Execution.ExecutionScope Scope=null!;
        protected override object? Invoke(MethodInfo? method,object?[]? arguments){
            switch(method!.Name){
                case "Write":
                    this.Results.Add(Written(arguments![0]!));
                    return null;
                case "Assign" when !IsResult(arguments![0]!.GetType()):
                    return new Func<IEnumerable<int>,Action<int>,int>(Assign).Method.GetGenericMethodDefinition().MakeGenericMethod(method.GetGenericArguments())
                        .Invoke(null,BindingFlags.DoNotWrapExceptions,null,arguments,null);
                case "SuppressRowCountNotification" or "Complete" or "CompleteWrite" or "RecordIdentity" or "RestoreOnRollback":return null;
                case "get_WorkScope":return this.Scope;
                case "get_ReturnStatus" or "get_TransactionCount":return 0;
                case "get_TransactionState":return (short)0;
                default:throw new NotSupportedException(method.Name);
            }
        }
        private static int Assign<TRow>(IEnumerable<TRow> rows,Action<TRow> assign){
            var count=0;
            foreach(var row in rows){
                assign(row);
                count++;
            }
            return count;
        }
    }
    private static bool IsResult(Type type)=>type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(ResultSet<>);
    // 行の型は手続きごとに違うので、結果に付いた型で読む。
    private static CrossResult Written(object result)=>(CrossResult)new Func<ResultSet<int>,CrossResult>(Written).Method.GetGenericMethodDefinition()
        .MakeGenericMethod(result.GetType().GenericTypeArguments).Invoke(null,BindingFlags.DoNotWrapExceptions,null,[result],null)!;
    private static CrossResult Written<TRow>(ResultSet<TRow> set)=>
        new([..set.Columns!.Select(static column=>Column(column.Name,column.Type))],true,[..set.Rows.Select(static row=>Texts(RowValues<TRow>.Read(row)))]);
    private static CrossResultColumn Column(string name,Type type)=>new(name,Neutral(type),"",true);
    private static string?[] Texts(IEnumerable<object?> values)=>[..values.Select(static value=>SqlServerImportSource.ToSqlValue(value) is{} plain?CrossValue.Text(plain,Neutral(plain.GetType())):null)];
    private static object? Value(string? text,Type type)=>text is null?null:Seamless.Database.SqlRowValues.Convert(CrossValue.Parse(text,Neutral(type))!,type);
    private static string Neutral(Type type){
        type=Nullable.GetUnderlyingType(type)??type;
        type=SqlServerImportSource.SqlValueType(type)??type;
        return type==typeof(byte)?"byte":type==typeof(short)?"short":type==typeof(int)?"int":type==typeof(long)?"long":type==typeof(bool)?"bool":type==typeof(decimal)?"decimal"
            :type==typeof(float)?"float":type==typeof(double)?"double":type==typeof(string)?"string":type==typeof(DateOnly)?"date":type==typeof(DateTime)?"datetime"
            :type==typeof(Guid)?"guid":type==typeof(byte[])?"bytes":type==typeof(TimeOnly)||type==typeof(TimeSpan)?"time":throw new NotSupportedException("種類を決めていない型: "+type);
    }
    // 普通の C# の計算は .NET の例外で失敗する。ゲートウェイは、これを SQL Server の番号にして返す。
    private static int? Number(Exception error)=>error switch{
        SqlFunctionException function=>function.Number,
        SqlQueryException query=>query.Number,
        DivideByZeroException=>8134,
        OverflowException=>8115,
        ArgumentOutOfRangeException{TargetSite.DeclaringType:var owner} when owner==typeof(DateTime)||owner==typeof(DateOnly)=>517,
        _=>null
    };
    public void Dispose(){
        this.read?.Dispose();
        this.database.Dispose();
        this.context.Unload();
    }

    internal sealed class Rows(CrossTable[] tables):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
            var table=tables.Single(table=>"dbo."+table.Name==key.Name);
            var shape=GeneratedRecordShape.TryCreate(typeof(TRecord))!;
            foreach(var row in table.Rows){
                yield return (TRecord)shape.Create(name=>{
                    var property=typeof(TRecord).GetProperty(name)!;
                    var index=Array.FindIndex(table.Columns,column=>column.Name==DatabaseNames.Of(property));
                    var type=property.PropertyType;
                    return row[index] is null?null:Seamless.Database.SqlRowValues.Convert(CrossValue.Parse(row[index],table.Columns[index].Type)!,type);
                });
            }
        }
    }
}
