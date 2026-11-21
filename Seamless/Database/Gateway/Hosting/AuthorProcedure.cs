using System.Reflection;
using System.Runtime.CompilerServices;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.Gateway.Tds;
using Seamless.Execution;
using Seamless.Transactions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Database.Gateway.Hosting;

internal sealed class AuthorProcedure(MethodInfo method,Type receiver,IReadOnlyList<ParameterInfo> inputs,int outputIndex,string? source){
    internal Type Receiver=>receiver;
    internal string? Source=>source;

    internal static DatabaseRoutineDefinition[] Discover(DatabaseContainer instance,DatabaseCatalog catalog,string authorSource){
        var database=instance.GetType();
        var authored=CSharpSyntaxTree.ParseText(authorSource).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Where(method=>method.AttributeLists.Count!=0).ToLookup(method=>method.Identifier.ValueText);
        var receivers=new Dictionary<Type,(string Schema,bool Writes)>();
        var rootSchema=catalog.Schemas.FirstOrDefault(schema=>schema.Name.Equals("dbo",StringComparison.OrdinalIgnoreCase))?.Name;
        if(rootSchema is null&&catalog.Schemas.Count==1){rootSchema=catalog.Schemas[0].Name;}
        if(rootSchema is not null){AddReceivers("",rootSchema);}
        foreach(var schema in catalog.Schemas){
            var owner=database.GetProperties().FirstOrDefault(p=>typeof(DatabaseSchema).IsAssignableFrom(p.PropertyType)&&
                p.GetValue(instance) is DatabaseSchema value&&value.Name==schema.Name);
            if(owner is not null){AddReceivers(owner.Name,schema.Name);}
        }
        var names=new HashSet<(string,string)>(catalog.Schemas.SelectMany(s=>s.Routines.Select(r=>(s.Name.ToUpperInvariant(),r.Name.ToUpperInvariant()))));
        var procedures=new List<DatabaseRoutineDefinition>();
        foreach(var type in database.Assembly.GetTypes().Where(type=>!type.IsNested)){
            foreach(var method in type.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly)){
                if(!method.IsDefined(typeof(ProcedureAttribute),false)){continue;}
                var arguments=method.GetParameters();
                if(!method.IsPublic||!method.IsStatic||method.IsGenericMethod||arguments.Length==0
                    ||type.Namespace!=database.Namespace+".Procedures"||!receivers.TryGetValue(arguments[0].ParameterType,out var target)
                    ||!names.Add((target.Schema.ToUpperInvariant(),method.Name.ToUpperInvariant()))){
                    throw Invalid(method,"Use a unique public procedure on the generated reader or transaction in the Procedures namespace.");
                }
                var outputIndex=Array.FindIndex(arguments,1,p=>p.ParameterType==typeof(IProcedureOutput));
                var parameters=arguments.Skip(1).Where((_,i)=>i+1!=outputIndex).ToArray();
                if(parameters.Length>64||parameters.Any(p=>p.IsIn||p.IsOptional||p.Name is null)){
                    throw Invalid(method,"Unsupported SQL argument declaration.");
                }
                var returnType=method.ReturnType;
                var core=Unwrap(returnType);
                var count=returnType==typeof(void)||returnType==typeof(int)?0:ValidateShape(core,method);
                if(outputIndex>=0&&count!=0){throw Invalid(method,"Use either returned result sets or IProcedureOutput.");}
                var nullability=new NullabilityInfoContext();
                var sqlParameters=parameters.Select((parameter,i)=>new ParameterCatalog(i+1,"@"+parameter.Name,
                    SqlTypeOf(ElementType(parameter.ParameterType),Nullable.GetUnderlyingType(ElementType(parameter.ParameterType)) is not null
                        ||nullability.Create(parameter).ReadState==NullabilityState.Nullable),parameter.ParameterType.IsByRef)).ToArray();
                if(sqlParameters.Any(parameter=>parameter.IsOutput&&!SqlExecutionEngine.SupportsOutput(ComparisonHost.ToSqlType(parameter.Type)))){
                    throw Invalid(method,"Unsupported SQL OUTPUT type.");
                }
                var definition=new RoutineCatalog(target.Schema,method.Name,RoutineKind.StoredProcedure,null,sqlParameters,[],null,target.Writes,count,1);
                var matches=authored[method.Name].Where(node=>node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText==type.Name
                    &&node.ParameterList.Parameters.Count==arguments.Length-1).Take(2).ToArray();
                procedures.Add(new(target.Schema,method.Name,null,definition){Author=new(method,arguments[0].ParameterType,parameters,outputIndex,
                    matches is [var declaration]?declaration.ToString():null)});
            }
        }
        return procedures.ToArray();

        void AddReceivers(string prefix,string schema){
            foreach(var (suffix,writes) in new[]{("Reader",false),("Transaction",true)}){
                if(database.GetNestedType("I"+prefix+suffix,BindingFlags.Public) is{} type){receivers.Add(type,(schema,writes));}
            }
        }
    }

    internal int Invoke(object entry,IReadOnlyList<SqlParameter> parameters,IReadOnlyDictionary<string,object?> input,
        Dictionary<string,object?> output,IProcedureOutput results){
        var arguments=new object?[inputs.Count+(outputIndex<0?1:2)];
        arguments[0]=entry;
        if(outputIndex>=0){arguments[outputIndex]=results;}
        for(var i=0;i<inputs.Count;i++){
            if(inputs[i].IsOut){continue;}
            var parameter=parameters[i];
            var converted=SqlScalarConversion.Assign(input[parameter.Name],parameter.Type);
            if(converted is null&&!parameter.IsNullable){throw new SqlQueryException($"NULL is not allowed for {parameter.Name}.",515);}
            arguments[Position(i)]=converted;
        }
        object? returned;
        try{returned=method.Invoke(null,arguments);}
        catch(TargetInvocationException error) when(error.InnerException is{} cause){
            global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();throw;
        }
        for(var i=0;i<inputs.Count;i++){
            if(inputs[i].ParameterType.IsByRef){output.Add(parameters[i].Name,SqlScalarConversion.Assign(arguments[Position(i)],parameters[i].Type));}
        }
        var status=returned is int value?value:0;
        if(IsProcedureResult(method.ReturnType)){
            if(returned is null){throw Invalid(method,"The returned procedure result is null.");}
            status=(int)method.ReturnType.GetProperty(nameof(ProcedureResult<int>.ReturnStatus))!.GetValue(returned)!;
            returned=method.ReturnType.GetProperty(nameof(ProcedureResult<int>.Results))!.GetValue(returned);
        }
        if(returned is not int&&method.ReturnType!=typeof(void)){WriteReturned(returned,results);}
        return status;
        int Position(int index)=>outputIndex>=0&&index+1>=outputIndex?index+2:index+1;
    }

    private static void WriteReturned(object? value,IProcedureOutput output){
        if(value is ITuple tuple){for(var i=0;i<tuple.Length;i++){WriteReturned(tuple[i],output);}return;}
        if(value is ResultSet dynamic){output.Write(dynamic);return;}
        if(value is null){throw new InvalidDataException("A procedure result set cannot be null.");}
        var type=value.GetType();
        typeof(IProcedureOutput).GetMethods().Single(method=>method.IsGenericMethodDefinition).MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(output,[value]);
    }

    internal static ResultColumn[] Shape(Type row){
        var nullability=new NullabilityInfoContext();
        var columns=row.GetProperties(BindingFlags.Public|BindingFlags.Instance)
            .Where(property=>property.GetMethod?.IsPublic==true&&property.GetIndexParameters().Length==0)
            .Select(property=>new ResultColumn(property.Name,property.PropertyType,
                Nullable.GetUnderlyingType(property.PropertyType) is not null||nullability.Create(property).ReadState==NullabilityState.Nullable)).ToArray();
        if(columns.Length==0){throw new InvalidDataException("A typed procedure result must have named columns.");}
        foreach(var column in columns){_=SqlTypeOf(column.Type,column.IsNullable);}
        return columns;
    }
    private static int ValidateShape(Type type,MethodInfo method){
        if(type==typeof(ResultSet)){return 1;}
        if(type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(ResultSet<>)){_=Shape(type.GetGenericArguments()[0]);return 1;}
        if(type.IsValueType&&type.FullName?.StartsWith("System.ValueTuple`",StringComparison.Ordinal)==true){return type.GetGenericArguments().Sum(item=>ValidateShape(item,method));}
        throw Invalid(method,"Use void, int, a result set, a tuple of result sets or ProcedureResult.");
    }
    private static Type Unwrap(Type type)=>IsProcedureResult(type)?type.GetGenericArguments()[0]:type;
    private static bool IsProcedureResult(Type type)=>type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(ProcedureResult<>);
    private static Type ElementType(Type type)=>type.IsByRef?type.GetElementType()!:type;
    private static InvalidDataException Invalid(MethodInfo method,string message)=>new($"Procedure {method.Name}: {message}");

    internal static DatabaseType SqlTypeOf(Type clr,bool nullable){
        clr=Nullable.GetUnderlyingType(clr)??clr;
        var kind=clr==typeof(int)?DatabaseTypeKind.Int32:clr==typeof(long)?DatabaseTypeKind.Int64:
            clr==typeof(short)?DatabaseTypeKind.Int16:clr==typeof(byte)?DatabaseTypeKind.Byte:
            clr==typeof(bool)?DatabaseTypeKind.Boolean:clr==typeof(decimal)?DatabaseTypeKind.Decimal:
            clr==typeof(double)?DatabaseTypeKind.Double:clr==typeof(float)?DatabaseTypeKind.Single:
            clr==typeof(string)?DatabaseTypeKind.String:clr==typeof(byte[])?DatabaseTypeKind.Binary:
            clr==typeof(Guid)?DatabaseTypeKind.Guid:clr==typeof(DateTime)?DatabaseTypeKind.DateTime:
            clr==typeof(DateOnly)?DatabaseTypeKind.Date:clr==typeof(TimeOnly)?DatabaseTypeKind.Time:
            clr==typeof(DateTimeOffset)?DatabaseTypeKind.DateTimeOffset:throw new InvalidDataException("Unsupported procedure SQL type "+clr.Name+".");
        return new(kind,nullable,kind is DatabaseTypeKind.String or DatabaseTypeKind.Binary?4000:null,
            kind==DatabaseTypeKind.Decimal?(byte)28:null,kind==DatabaseTypeKind.Decimal?(byte)10:null);
    }
}

internal sealed class ProcedureReceiverLease:IDisposable{
    private Action<string,bool>? demand;
    internal ProcedureReceiverLease(InProcessDatabaseAdapter adapter,AuthorProcedure procedure,TransactionScope? scope,Action<string,bool> demand){
        this.demand=demand;
        var factory=adapter.Database.GetType().GetMethod("__OpenProcedureReceiver",BindingFlags.Instance|BindingFlags.NonPublic)
            ??throw new InvalidDataException("The generated procedure receiver is unavailable.");
        this.Value=factory.Invoke(adapter.Database,[procedure.Receiver,scope,(Action<string,bool>)Demand])!;
    }
    internal object Value{get;}
    private void Demand(string path,bool write)=>(this.demand??throw new ObjectDisposedException(nameof(ProcedureReceiverLease)))(path,write);
    public void Dispose()=>this.demand=null;
}

internal sealed class AuthorProcedureOutput(ExecutionScope storage,CancellationToken cancellation):IProcedureOutput,IDisposable{
    private readonly List<QueryResult> results=[];
    private bool disposed;
    internal IReadOnlyList<QueryResult> Results=>this.results;
    public void Write<TRow>(ResultSet<TRow> result){
        ArgumentNullException.ThrowIfNull(result);
        var columns=AuthorProcedure.Shape(typeof(TRow));
        var properties=columns.Select(column=>typeof(TRow).GetProperty(column.Name)!).ToArray();
        this.Write(new ResultSet(columns,result.Rows.Select(row=>properties.Select(property=>property.GetValue(row)).ToArray())));
    }
    public void Write(ResultSet result){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        ArgumentNullException.ThrowIfNull(result);
        if(this.results.Count>=64||result.Columns.Count is <1 or >1024){throw new SqlQueryException("Procedure result limit exceeded.",40515);}
        var types=result.Columns.Select(column=>AuthorProcedure.SqlTypeOf(column.Type,column.IsNullable)).Select(ComparisonHost.ToSqlType).ToArray();
        var columns=result.Columns.Select((column,index)=>new ColumnMetadata(column.Name,types[index].ClrType,types[index].Name,
            column.IsNullable,false,index,types[index].Length,types[index].Precision,types[index].Scale)).ToArray();
        TdsPacketWriter.ValidateMetadata(columns);
        this.results.Add(new(columns,SqlQueryResult.StoreRows(storage,Rows()),-1){StatementKind=SqlCommandKind.Select});
        IEnumerable<object?[]> Rows(){
            foreach(var row in result.Rows){
                cancellation.ThrowIfCancellationRequested();
                TdsPacketWriter.ValidateRow(row,columns.Length);
                var converted=new object?[row.Length];
                for(var i=0;i<row.Length;i++){
                    var value=SqlScalarConversion.Assign(row[i],types[i]);
                    if(value is null&&!columns[i].IsNullable){throw new InvalidDataException("A procedure result column is not nullable.");}
                    converted[i]=value;
                }
                yield return converted;
            }
        }
    }
    public void Dispose()=>this.disposed=true;
}
