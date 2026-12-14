using System.Reflection;
using System.Linq.Expressions;
using global::System.Runtime.Loader;
using Seamless.Collections;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using NativeBit=Seamless.Database.SqlServer.Types.Bit;

namespace Seamless.Database.Gateway.Hosting;

/// <summary>検証対象と稼働サーバーが同じ型付き保存データを開く。</summary>
public sealed class ComparisonHost:IDisposable{
    private readonly List<DatabaseContainer> opened=[];
    private FileStream? storageLease;
    public DatabaseRegistry Databases{get;}
    public ComparisonGeneration Generation{get;}
    public ComparisonHost(string directory,bool requireValidated=true){
        directory=Path.GetFullPath(directory);this.Generation=ComparisonGeneration.Read(directory);
        if(requireValidated&&this.Generation.State is not ("Validated" or "Active")){throw new InvalidDataException("Only a fully validated generation can be served.");}
        Directory.CreateDirectory(Path.Combine(directory,"data"));this.storageLease=new FileStream(Path.Combine(directory,"data",".seamless-open.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        this.Databases=new(this.Generation.CapturedUtc.UtcTicks);
        var assembly=AssemblyLoadContext.Default.LoadFromAssemblyPath(ComparisonGeneration.ResolveManagedPath(directory,this.Generation.SchemaAssembly));
        try{
            foreach(var item in this.Generation.Databases){
                var type=assembly.GetType(item.TypeFullName,true)!;
                if(type.GetField("GeneratedSchemaFingerprint")?.GetRawConstantValue() as string!=item.Fingerprint){throw new InvalidDataException($"Schema assembly mismatch: {item.Name}.");}
                var options=DatabaseContainerOptions.OnStorage(ComparisonGeneration.ResolveManagedPath(directory,"data/"+item.StorageKey));
                var sizing=Path.Combine(options.StorageDirectory!,"storage-options.json");if(!Directory.Exists(options.StorageDirectory)||!File.Exists(sizing)){throw new InvalidDataException($"Imported storage is missing for '{item.Name}'.");}if(File.Exists(sizing)){options=global::System.Text.Json.JsonSerializer.Deserialize<DatabaseContainerOptions>(File.ReadAllText(sizing))??throw new InvalidDataException("Invalid storage options.");options=options with{StorageDirectory=ComparisonGeneration.ResolveManagedPath(directory,"data/"+item.StorageKey)};}
                ValidateRuntimeProfile(item,type,options);
                var database=(DatabaseContainer)Activator.CreateInstance(type,[options])!;this.opened.Add(database);
                var adapter=new InProcessDatabaseAdapter(database,item.Tables,item.Catalog);
                var sourceViews=item.Catalog.Schemas.SelectMany(schema=>schema.Views
                    .Where(view=>view.Definition is not null).Select(view=>new GatewayViewSelect(schema.Name,view.Name,view.Definition!))).ToArray();
                var views=adapter.IncludeNativeViews(item.Name,[],sourceViews);
                var routines=ResolveRoutines(item,assembly,database);
                this.Databases.Register(item.Name,adapter,item.Catalog.SqlOrigin,item.ReadOnly,item.Fingerprint,views,routines,item.Catalog.DefaultCollation);
            }
        }catch{this.Dispose();throw;}
    }
    /// <summary>manifest、生成型、保存形式の不一致を開く前に拒否する。</summary>
    public static void ValidateRuntimeProfile(ComparisonDatabase item,Type type,DatabaseContainerOptions options){
        ArgumentNullException.ThrowIfNull(item);ArgumentNullException.ThrowIfNull(type);ArgumentNullException.ThrowIfNull(options);
        if(type.FullName!=item.TypeFullName||type.GetField("GeneratedSchemaFingerprint")?.GetRawConstantValue() as string!=item.Fingerprint){throw new InvalidDataException("Schema assembly mismatch: "+item.Name);}
        var runtime=typeof(RuntimeSqlDatabaseContainer).IsAssignableFrom(type);
        if(runtime!=item.RuntimeSqlEnabled){throw new InvalidDataException("Runtime SQL manifest and generated type disagree: "+item.Name);}
        if(runtime&&(item.GeneratedNamespace!="Seamless.Generated."+item.GeneratedName||!item.GeneratedName.EndsWith("_RuntimeSqlV1",StringComparison.Ordinal))){throw new InvalidDataException("Invalid runtime SQL storage profile: "+item.Name);}
    }
    /// <summary>生成時の対応表を実アセンブリの署名と照合する。古い世代は再生成を要求する。</summary>
    public static IReadOnlyList<DatabaseRoutineDefinition>ResolveRoutines(ComparisonDatabase item,Assembly assembly,DatabaseContainer? database=null)=>
        ResolveRoutines(item,assembly,bindNativeScalar:database is not null);

    internal static IReadOnlyList<DatabaseRoutineDefinition>ResolveRoutines(ComparisonDatabase item,Assembly assembly,bool bindNativeScalar){
        var source=item.Catalog.Schemas.SelectMany(schema=>schema.Routines).ToArray();
        if(item.Routines.Count!=source.Length){throw new InvalidDataException("Generated routine bindings are missing or stale; rebuild generation: "+item.Name);}
        var bindings=item.Routines.ToDictionary(binding=>(binding.SourceSchemaName,binding.SourceName));
        var result=new List<DatabaseRoutineDefinition>();
        foreach(var routine in source){
            if(!bindings.TryGetValue((routine.SchemaName,routine.Name),out var binding)||binding.SourceDatabaseName!=item.Name||binding.Kind!=routine.Kind){throw new InvalidDataException("Generated routine identity mismatch: "+item.Name+"."+routine.SchemaName+"."+routine.Name);}
            var method=ResolveRoutineMethod(assembly,item.TypeNamespace,binding,routine);
            SqlNativeRoutine? native=null;
            if(!binding.IsStub){
                if(routine.Kind==RoutineKind.TableFunction){
                    if(!binding.RequiresReader){throw new InvalidDataException("Generated table routine must bind a read receiver: "+binding.MethodName);}
                }else{
                    if(!SqlServerRoutineCompiler.HasSupportedProfile(routine)){throw new InvalidDataException("Generated routine is outside the supported native scalar profile: "+binding.MethodName);}
                    if(bindNativeScalar){native=BindNativeRoutine(method,routine);}
                }
            }
            result.Add(new(routine.SchemaName,routine.Name,routine.Definition,routine,binding,native));
        }
        return result.AsReadOnly();
    }

    internal static SqlNativeRoutine BindImportedScalar(Type database,GeneratedRoutineBinding binding,RoutineCatalog routine){
        if(binding.RequiresReader||!SqlServerRoutineCompiler.HasSupportedProfile(routine)){
            throw new InvalidDataException("Generated routine is outside the supported native scalar profile: "+binding.MethodName);
        }
        return BindNativeRoutine(ResolveImportedScalarMethod(database,binding,routine),routine);
    }

    internal static NativeScalarReader BindImportedReaderScalar(Type database,GeneratedRoutineBinding binding,RoutineCatalog routine){
        if(!binding.RequiresReader||routine.HasMutation||routine.ReturnType is null
            ||routine.Parameters.Any(static parameter=>parameter.IsOutput||parameter.IsTableValued)){
            throw new InvalidDataException("The generated table-reading scalar is invalid: "+binding.MethodName);
        }
        return CompileScalar(ResolveImportedScalarMethod(database,binding,routine),routine);
    }

    private static MethodInfo ResolveImportedScalarMethod(Type database,GeneratedRoutineBinding binding,RoutineCatalog routine){
        if(binding.IsStub||binding.Kind!=RoutineKind.ScalarFunction||binding.SourceSchemaName!=routine.SchemaName||binding.SourceName!=routine.Name){
            throw new InvalidDataException("Generated scalar routine identity mismatch: "+binding.MethodName);
        }
        var method=ResolveRoutineMethod(database.Assembly,database.Namespace!,binding,routine);
        var receiver=method.GetParameters()[0].ParameterType;
        if(!IsRoutineReader(database,receiver)){
            throw new InvalidDataException("The generated scalar reader is invalid: "+binding.MethodName);
        }
        return method;
    }

    private static MethodInfo ResolveRoutineMethod(Assembly assembly,string typeNamespace,GeneratedRoutineBinding binding,RoutineCatalog routine){
        var type=assembly.GetType(binding.DeclaringTypeName,true)!;
        // 拡張メソッドは受け手が先頭の静的メソッド。既存の公開版では Functions に置かれている。
        var function=routine.Kind is RoutineKind.ScalarFunction or RoutineKind.TableFunction;
        if(type.Assembly!=assembly||(function?!(type.IsAbstract&&type.IsSealed)||
            type.Namespace!=typeNamespace+".Extensions"&&type.Namespace!=typeNamespace+".Functions":
            !typeof(DatabaseSchema).IsAssignableFrom(type)||type.Namespace!=typeNamespace+".Schemas")){throw new InvalidDataException("Generated routine declaring type mismatch.");}
        var flags=BindingFlags.Public|BindingFlags.DeclaredOnly|(function?BindingFlags.Static:BindingFlags.Instance);
        var methods=type.GetMethods(flags).Where(method=>method.Name==binding.MethodName).ToArray();
        if(methods.Length!=1||methods[0].IsGenericMethod){throw new InvalidDataException("Generated routine method is missing or ambiguous: "+binding.MethodName);}
        var method=methods[0];var parameters=method.GetParameters();var declared=routine.Parameters.OrderBy(parameter=>parameter.Ordinal).ToArray();
        if(function){
            if(parameters.Length==0||!parameters[0].ParameterType.IsInterface){throw new InvalidDataException("Generated routine receiver is missing: "+binding.MethodName);}
            parameters=parameters[1..];
        }
        if(parameters.Length!=declared.Length){throw new InvalidDataException("Generated routine parameter count mismatch.");}
        for(var index=0;index<parameters.Length;index++){
            var expected=RoutineRuntimeType(declared[index].Type);var actual=parameters[index].ParameterType;
            if(actual.IsByRef){actual=actual.GetElementType()!;}
            if(actual!=expected||parameters[index].IsOut!=declared[index].IsOutput){throw new InvalidDataException("Generated routine parameter signature mismatch: "+binding.MethodName);}
        }
        var returnMatches=routine.Kind switch{
            RoutineKind.ScalarFunction=>method.ReturnType==(routine.ReturnType is null?typeof(object):RoutineRuntimeType(routine.ReturnType)),
            RoutineKind.TableFunction=>method.ReturnType.IsGenericType&&
                (method.ReturnType.GetGenericTypeDefinition()==typeof(global::Seamless.Collections.ISet<>)||
                    binding.RequiresReader&&method.ReturnType.GetGenericTypeDefinition()==typeof(IEnumerable<>)),
            RoutineKind.StoredProcedure=>method.ReturnType.IsGenericType&&method.ReturnType.GetGenericTypeDefinition()==typeof(StoredProcedure<>),
            _=>throw new InvalidDataException("Unknown routine kind.")};
        if(!returnMatches){throw new InvalidDataException("Generated routine return type mismatch: "+binding.MethodName);}
        if(string.IsNullOrWhiteSpace(binding.CSharpSource)||string.IsNullOrWhiteSpace(binding.SourceFile)){throw new InvalidDataException("Generated routine source is missing.");}
        return method;
    }
    private static bool IsRoutineReader(Type database,Type receiver)=>DatabaseNames.ReaderDatabase(receiver)==database;

    private static SqlNativeRoutine BindNativeRoutine(MethodInfo method,RoutineCatalog routine){
        var compiled=CompileScalar(method,routine);
        return compiled.Bind(args=>compiled.Invoke(null,args));
    }
    private static NativeScalarReader CompileScalar(MethodInfo method,RoutineCatalog routine){
        var (receiverType,invoke)=CompileReaderInvocation(method);
        var parameters=RoutineParameters(routine);
        var returnType=routine.ReturnType??throw new InvalidDataException("Generated scalar result metadata is missing.");
        if(returnType.RuntimeType==typeof(NativeBit)){
            return new(receiverType,parameters,ToSqlType(returnType),returnType.IsNullable,(target,args)=>{
                var result=invoke(target,args);
                if(result is NativeBit bit){return (bool)bit;}
                return result;
            });
        }
        return new(receiverType,parameters,ToSqlType(returnType),returnType.IsNullable,invoke);
    }
    internal static NativeTableReader BindImportedTable(Type database,GeneratedRoutineBinding binding,RoutineCatalog routine){
        if(binding.IsStub||!binding.RequiresReader||binding.Kind!=RoutineKind.TableFunction||routine.Kind!=RoutineKind.TableFunction
            ||binding.SourceSchemaName!=routine.SchemaName||binding.SourceName!=routine.Name||routine.ResultColumns.Count==0
            ||routine.Parameters.Any(parameter=>parameter.IsOutput||parameter.IsTableValued)){
            throw new InvalidDataException("Generated table routine identity or signature mismatch: "+binding.MethodName);
        }
        var method=ResolveRoutineMethod(database.Assembly,database.Namespace!,binding,routine);
        var (receiver,invoke)=CompileReaderInvocation(method);
        if(!IsRoutineReader(database,receiver)){
            throw new InvalidDataException("Generated table routine reader is invalid: "+binding.MethodName);
        }
        var row=method.ReturnType.GetGenericArguments()[0];
        var members=row.GetConstructors().Single(constructor=>constructor.GetParameters().Length==routine.ResultColumns.Count).GetParameters();
        var properties=members.Select(member=>row.GetProperty(member.Name!)??throw new InvalidDataException("Generated result column is missing.")).ToArray();
        var columns=routine.ResultColumns.Select((column,index)=>{
            var propertyType=properties[index].PropertyType;
            if(propertyType!=RoutineRuntimeType(column.Type)&&!MatchesFixedText(propertyType,column.Type)){
                throw new InvalidDataException("Generated result column type differs from SQL metadata.");
            }
            return new SqlColumn(column.Name,ToSqlType(column.Type),column.Type.IsNullable,Ordinal:index);
        }).ToArray();
        return new(receiver,RoutineParameters(routine),columns,(target,args)=>Rows(target,args));

        IEnumerable<object?[]> Rows(object? target,IReadOnlyList<object?> args){
            var result=(global::System.Collections.IEnumerable)invoke(target,args)!;
            foreach(var item in SqlServer.Functions.SqlProjection.ReadSqlRows(result)){
                var values=new object?[properties.Length];
                for(var index=0;index<values.Length;index++){
                    var value=properties[index].GetValue(item);
                    values[index]=value switch{NativeBit bit=>(bool)bit,IFixedText fixedText=>fixedText.ToString(),_=>value};
                }
                yield return values;
            }
        }

        static bool MatchesFixedText(Type propertyType,DatabaseType column){
            var nullable=Nullable.GetUnderlyingType(propertyType);
            var text=nullable??propertyType;
            return (nullable is not null)==column.IsNullable&&column.SqlTypeName=="nvarchar"&&
                text.IsGenericType&&text.GetGenericTypeDefinition()==typeof(FixedText<>)&&
                text.GetProperty(nameof(FixedText<>.Capacity))?.GetValue(null) is int width&&width==column.MaximumLength;
        }
    }
    private static SqlParameter[] RoutineParameters(RoutineCatalog routine)=>routine.Parameters.OrderBy(parameter=>parameter.Ordinal)
        .Select(parameter=>new SqlParameter(parameter.Name,ToSqlType(parameter.Type),parameter.Type.IsNullable)).ToArray();
    internal static (Type Receiver,Func<object?,IReadOnlyList<object?>,object?> Invoke) CompileReaderInvocation(MethodInfo method){
        var receiver=Expression.Parameter(typeof(object),"receiver");
        var arguments=Expression.Parameter(typeof(IReadOnlyList<object?>),"arguments");
        var indexer=typeof(IReadOnlyList<object?>).GetProperty("Item")??throw new InvalidOperationException("Argument indexer is unavailable.");
        var methodParameters=method.GetParameters();var converted=new Expression[methodParameters.Length];
        var receiverType=methodParameters[0].ParameterType;
        converted[0]=Expression.Convert(receiver,receiverType);
        for(var i=1;i<converted.Length;i++){
            var type=methodParameters[i].ParameterType;
            Expression value=Expression.Property(arguments,indexer,Expression.Constant(i-1));
            if((Nullable.GetUnderlyingType(type)??type)==typeof(NativeBit)){
                value=Expression.Call(typeof(ComparisonHost),nameof(ToNativeBit),null,value);
            }
            converted[i]=Expression.Convert(value,type);
        }
        var call=Expression.Call(method,converted);
        var body=Expression.Convert(call,typeof(object));
        var invoke=Expression.Lambda<Func<object?,IReadOnlyList<object?>,object?>>(body,receiver,arguments).Compile();
        return(receiverType,invoke);
    }
    private static NativeBit? ToNativeBit(object? value)=>value switch{true=>NativeBit.One,false=>NativeBit.Zero,null=>null,_=>throw new InvalidCastException("Expected a SQL bit argument.")};
    private static Type RoutineRuntimeType(DatabaseType type){
        var runtime=type.RuntimeType;if(runtime is null){if(type.Kind==DatabaseTypeKind.Object){runtime=typeof(object);}else{runtime=ToSqlType(type).ClrType;}}
        if(type.IsNullable&&runtime.IsValueType&&Nullable.GetUnderlyingType(runtime)is null){runtime=typeof(Nullable<>).MakeGenericType(runtime);}
        return runtime;
    }
    private static string QuotePath(string name)=>string.Join(".",name.Split('.').Select(s=>"["+s.Replace("]","]]")+ "]"));
    public static SqlType ToSqlType(DatabaseType type)=>DatabaseSqlType.ToSqlType(type);
    public void Dispose(){foreach(var database in this.opened.AsEnumerable().Reverse()){database.Dispose();}this.opened.Clear();this.storageLease?.Dispose();this.storageLease=null;}
}
