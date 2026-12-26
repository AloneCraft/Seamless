using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Gateway.Tds;
using Seamless.Execution;
using Seamless.Transactions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SqlProcedureStatement=Microsoft.SqlServer.TransactSql.ScriptDom.ProcedureStatementBody;

namespace Seamless.Database.Gateway.Hosting;

internal sealed class AuthorProcedure(MethodInfo method,Type receiver,IReadOnlyList<ParameterInfo> inputs,int outputIndex,string? source,
    IReadOnlyList<SqlParameter>? importedParameters=null){
    internal Type Receiver=>receiver;
    internal bool IsImported=>importedParameters is not null;
    /// <summary>取引と TRY を C# の文として持ち、文ごとに確定する手続きか。</summary>
    internal bool RunsByStatement=>method.GetParameters() is [_,{} control,..]&&control.ParameterType==typeof(IProcedureExecution);
    internal bool CanBeCalledWithoutResults=>importedParameters is {Count:0}&&(method.ReturnType==typeof(int)||method.ReturnType==typeof(void));
    internal string? Source=>source;
    internal IReadOnlyList<SqlParameter> Parameters(RoutineCatalog catalog)=>importedParameters
        ??catalog.Parameters.Select(parameter=>parameter.IsTableValued?SqlParameter.Table(parameter.Name):new SqlParameter(parameter.Name,ComparisonHost.ToSqlType(parameter.Type),parameter.Type.IsNullable)).ToArray();

    internal static AuthorProcedure BindImported(Type database,GeneratedRoutineBinding binding,RoutineCatalog catalog,SqlDialect dialect){
        var declaring=database.Assembly.GetType(binding.DeclaringTypeName);
        var method=declaring?.GetMethod(binding.MethodName,BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly);
        if(method is null||declaring!.Namespace!=database.Namespace+".Procedures"||method.IsGenericMethod){
            throw new InvalidDataException("The generated procedure method is missing or invalid: "+binding.MethodName);
        }
        var arguments=method.GetParameters();
        var outputType=catalog.HasMutation?typeof(ISqlProcedureWriter):typeof(ISqlProcedureOutput);
        var byStatement=arguments.Length>=2&&arguments[1].ParameterType==typeof(IProcedureExecution);
        var hasOutput=byStatement||arguments.Length>=2&&(arguments[1].ParameterType==outputType
            ||arguments[1].ParameterType==(catalog.HasMutation?typeof(ISqlProcedureWriteControl):typeof(ISqlProcedureControl)));
        var firstInput=1;
        if(hasOutput){firstInput=2;}
        if(catalog.HasMutation&&!hasOutput
            ||(hasOutput?method.ReturnType!=typeof(void)&&method.ReturnType!=typeof(int):!(method.ReturnType.IsGenericType&&method.ReturnType.GetGenericTypeDefinition()==typeof(ResultSet<>)))
            ||arguments.Length!=catalog.Parameters.Count+firstInput
            ||!IsReceiver(database,arguments[0].ParameterType,catalog.HasMutation&&!byStatement)){
            throw Invalid(method,"The generated reader or parameter signature is invalid.");
        }
        // 宣言を読めるのは T-SQL だけ。Oracle の目録は、T-SQL へ直した定義を持つ。ほかの製品の手続きは、目録の引数だけで照合する。省ける引数は、取り込みの時に知らせてある。
        var readable=dialect is SqlDialect.SqlServer or SqlDialect.Oracle;
        var statement=readable&&catalog.Definition is{} definition?SqlExecutionEngine.ParseAuthorizedStatement(definition) as SqlProcedureStatement:null;
        if(catalog.Definition is null||readable&&statement?.Parameters.Count!=catalog.Parameters.Count){
            throw Invalid(method,"The imported procedure parameter declaration is invalid.");
        }
        var declared=catalog.Parameters.OrderBy(parameter=>parameter.Ordinal).ToArray();
        var parameters=new SqlParameter[declared.Length];
        var optionalOutput=SqlRoutineSignatures.OptionalOutputOverload(method)?.GetParameters()[2];
        for(var i=0;i<declared.Length;i++){
            var parameter=declared[i];
            if(parameter.IsTableValued&&byStatement&&RowsType(arguments[i+firstInput].ParameterType) is not null){
                parameters[i]=SqlParameter.Table(parameter.Name);
                continue;
            }
            // 文を1つずつ訳した手続きは、smallmoney や XML も普通の C# の型で受け取る。
            var type=ComparisonHost.ToSqlType(byStatement?parameter.Type with{RuntimeType=null}:parameter.Type);
            var argument=arguments[i+firstInput];
            var actual=ElementType(argument.ParameterType);
            var written=statement?.Parameters[i];
            if(parameter.IsTableValued||argument.IsOut||argument.IsIn||parameter.IsOutput!=argument.ParameterType.IsByRef
                ||parameter.IsOutput&&!SqlExecutionEngine.SupportsOutput(type)||StoredType(actual)!=type.ClrType
                ||written is not null&&(parameter.IsOutput!=(written.Modifier==Microsoft.SqlServer.TransactSql.ScriptDom.ParameterModifier.Output)
                    ||!string.Equals(written.VariableName.Value,parameter.Name,StringComparison.OrdinalIgnoreCase))){
                throw Invalid(method,$"The generated parameter type differs from the SQL catalog. {parameter.Name}: {actual} / {type.Name}({type.Length}) {type.ClrType}");
            }
            var defaultExpression=written?.Value;
            if(parameter.IsOutput&&optionalOutput is not null){
                parameters[i]=new(parameter.Name,type,true){HasDefault=true,DefaultValue=optionalOutput.DefaultValue};
                continue;
            }
            parameters[i]=new(parameter.Name,type,parameter.Type.IsNullable||parameter.IsOutput){
                HasDefault=defaultExpression is not null,DefaultValue=SqlExecutionEngine.ProcedureDefault(defaultExpression,type)
            };
        }
        var output=-1;
        if(hasOutput){output=1;}
        return new(method,arguments[0].ParameterType,arguments[firstInput..],output,binding.CSharpSource,parameters);
    }

    // 読み取り口はスキーマ別の IReader。書き込み口と Container 直下の入口は Container の入れ子の型。
    private static bool IsReceiver(Type database,Type receiver,bool writes){
        if(!writes&&DatabaseNames.ReaderDatabase(receiver)==database){return true;}
        var suffix="Reader";
        if(writes){suffix="Transaction";}
        return receiver.IsInterface&&receiver.DeclaringType==database&&receiver.Name.EndsWith(suffix,StringComparison.Ordinal);
    }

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
                    ||type.Namespace!=database.Namespace+".Procedures"||!TryReceiver(arguments[0].ParameterType,out var target)
                    ||!names.Add((target.Schema.ToUpperInvariant(),method.Name.ToUpperInvariant()))){
                    throw Invalid(method,"Use a unique public procedure on the generated reader or transaction in the Procedures namespace.");
                }
                // 文を1つずつ実行する手続きは、読み取り口と実行の窓口を受け取り、書き込みも窓口から行う。
                var byStatement=arguments.Length>=2&&arguments[1].ParameterType==typeof(IProcedureExecution);
                if(byStatement&&(target.Writes||method.ReturnType!=typeof(void)&&method.ReturnType!=typeof(int))){
                    throw Invalid(method,"A statement procedure needs the generated reader and returns void or int.");
                }
                var outputIndex=byStatement?1:Array.FindIndex(arguments,1,p=>p.ParameterType==typeof(IProcedureOutput));
                var parameters=arguments.Skip(1).Where((_,i)=>i+1!=outputIndex).ToArray();
                if(parameters.Length>64||parameters.Any(p=>p.IsIn||p.IsOptional||p.Name is null)){
                    throw Invalid(method,"Unsupported SQL argument declaration.");
                }
                var returnType=method.ReturnType;
                var core=Unwrap(returnType);
                var count=returnType==typeof(void)||returnType==typeof(int)?0:ValidateShape(core,method);
                if(outputIndex>=0&&count!=0){throw Invalid(method,"Use either returned result sets or IProcedureOutput.");}
                var nullability=new NullabilityInfoContext();
                var sqlParameters=parameters.Select((parameter,i)=>byStatement&&RowsType(parameter.ParameterType) is not null
                    ?new ParameterCatalog(i+1,"@"+parameter.Name,new(DatabaseTypeKind.Object,true),false,true):new ParameterCatalog(i+1,"@"+parameter.Name,
                    SqlTypeOf(ElementType(parameter.ParameterType),Nullable.GetUnderlyingType(ElementType(parameter.ParameterType)) is not null
                        ||nullability.Create(parameter).ReadState==NullabilityState.Nullable),parameter.ParameterType.IsByRef)).ToArray();
                if(sqlParameters.Any(parameter=>parameter.IsOutput&&!SqlExecutionEngine.SupportsOutput(ComparisonHost.ToSqlType(parameter.Type)))){
                    throw Invalid(method,"Unsupported SQL OUTPUT type.");
                }
                var definition=new RoutineCatalog(target.Schema,method.Name,RoutineKind.StoredProcedure,null,sqlParameters,[],null,target.Writes||byStatement,count,1);
                var matches=authored[method.Name].Where(node=>node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText==type.Name
                    &&node.ParameterList.Parameters.Count==arguments.Length-(node.Parent is ExtensionBlockDeclarationSyntax?1:0)).Take(2).ToArray();
                procedures.Add(new(target.Schema,method.Name,null,definition){Author=new(method,arguments[0].ParameterType,parameters,outputIndex,
                    matches is [var declaration]?declaration.ToString():null)});
            }
        }
        return procedures.ToArray();

        bool TryReceiver(Type type,out (string Schema,bool Writes) target){
            if(receivers.TryGetValue(type,out target)){return true;}
            if(DatabaseNames.ReaderDatabase(type)!=database||DatabaseNames.ReceiverSchema(type) is not{} name
                ||catalog.Schemas.FirstOrDefault(schema=>schema.Name==name) is not{} owner){return false;}
            target=(owner.Name,false);
            receivers.Add(type,target);
            return true;
        }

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
            if(parameter.IsTable){
                var rows=input[parameter.Name];
                arguments[Position(i)]=rows==SqlParameter.NoRows?EmptyRows.MakeGenericMethod(RowsType(inputs[i].ParameterType)!).Invoke(null,null):rows;
                continue;
            }
            var converted=SqlScalarConversion.AssignArgument(input[parameter.Name],parameter.Type,parameter.Name);
            if(converted is null&&!parameter.IsNullable){throw new SqlQueryException($"NULL is not allowed for {parameter.Name}.",515);}
            // 階層型と空間型は、接続では SQL Server のバイト列、C# ではその型で受け渡す。
            var declared=ElementType(inputs[i].ParameterType);
            declared=Nullable.GetUnderlyingType(declared)??declared;
            arguments[Position(i)]=converted is byte[] bytes&&SqlServerUdtBinary.IsUdt(declared)?SqlServerUdtBinary.FromBinary(declared,bytes):converted;
        }
        object? returned;
        try{returned=method.Invoke(null,arguments);}
        catch(TargetInvocationException error) when(error.InnerException is{} cause){
            global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();throw;
        }
        for(var i=0;i<inputs.Count;i++){
            if(inputs[i].ParameterType.IsByRef){output.Add(parameters[i].Name,SqlScalarConversion.Assign(SqlServerUdtBinary.Stored(arguments[Position(i)]),parameters[i].Type));}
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

    /// <summary>行の並びを受け取る引数なら、1行の型。</summary>
    private static Type? RowsType(Type type)=>type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(global::Seamless.Collections.IUnorderedEnumerable<>)?type.GetGenericArguments()[0]:null;
    private static readonly MethodInfo EmptyRows=typeof(AuthorProcedure).GetMethod(nameof(NoRows),BindingFlags.NonPublic|BindingFlags.Static)!;
    private static global::Seamless.Collections.IUnorderedEnumerable<TRow> NoRows<TRow>()=>SqlProjection.ProjectRows(Array.Empty<TRow>(),static row=>row);
    internal bool AcceptsRows(int parameter,object? value)=>value==SqlParameter.NoRows
        ||inputs[parameter].ParameterType.IsInstanceOfType(value);

    private static void WriteReturned(object? value,IProcedureOutput output){
        if(value is ITuple tuple){for(var i=0;i<tuple.Length;i++){WriteReturned(tuple[i],output);}return;}
        if(value is ResultSet dynamic){output.Write(dynamic);return;}
        if(value is null){throw new InvalidDataException("A procedure result set cannot be null.");}
        var type=value.GetType();
        // 行はここで初めて読まれる。読む途中のエラーを、番号の付いたまま返す。
        typeof(IProcedureOutput).GetMethods().Single(method=>method.IsGenericMethodDefinition).MakeGenericMethod(type.GetGenericArguments()[0])
            .Invoke(output,BindingFlags.DoNotWrapExceptions,null,[value],null);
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
    internal static bool IsValueRow(Type row)=>row.Namespace=="System"||row.IsArray||SqlServerUdtBinary.IsUdt(row);
    private static int ValidateShape(Type type,MethodInfo method){
        if(type==typeof(ResultSet)){return 1;}
        if(type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(ResultSet<>)){
            // 値の組と1つの値は、返す時に ResultSet.Of の列で名前と型が決まる。
            if(type.GetGenericArguments()[0] is var row&&!IsValueRow(row)){_=Shape(row);}
            return 1;
        }
        if(type.IsValueType&&type.FullName?.StartsWith("System.ValueTuple`",StringComparison.Ordinal)==true){return type.GetGenericArguments().Sum(item=>ValidateShape(item,method));}
        throw Invalid(method,"Use void, int, a result set, a tuple of result sets or ProcedureResult.");
    }
    private static Type Unwrap(Type type)=>IsProcedureResult(type)?type.GetGenericArguments()[0]:type;
    private static bool IsProcedureResult(Type type)=>type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(ProcedureResult<>);
    private static Type ElementType(Type type)=>type.IsByRef?type.GetElementType()!:type;
    private static Type StoredType(Type type){
        type=Nullable.GetUnderlyingType(type)??type;
        return SqlServerUdtBinary.IsUdt(type)?typeof(byte[]):type;
    }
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

internal sealed class RoutineReceiverLease:IDisposable{
    private Action<string,bool>? demand;
    internal RoutineReceiverLease(InProcessDatabaseAdapter adapter,Type receiver,TransactionScope? scope,Action<string,bool> demand)
        :this(adapter,"__OpenProcedureReceiver",receiver,scope,demand){}
    internal RoutineReceiverLease(InProcessDatabaseAdapter adapter,Type receiver,Func<TransactionScope?> scope,Action<string,bool> demand)
        :this(adapter,"__OpenLiveProcedureReceiver",receiver,scope,demand){}
    private RoutineReceiverLease(InProcessDatabaseAdapter adapter,string opener,Type receiver,object? scope,Action<string,bool> demand){
        this.demand=demand;
        var factory=adapter.Database.GetType().GetMethod(opener,BindingFlags.Instance|BindingFlags.NonPublic)
            ??throw new InvalidDataException("The generated procedure receiver is unavailable.");
        this.Value=factory.Invoke(adapter.Database,[receiver,scope,(Action<string,bool>)Demand])!;
    }
    internal object Value{get;}
    private void Demand(string path,bool write)=>(this.demand??throw new ObjectDisposedException(nameof(RoutineReceiverLease)))(path,write);
    public void Dispose()=>this.demand=null;
}

internal sealed class AuthorProcedureOutput(ExecutionScope storage,CancellationToken cancellation,SessionContext session,string procedure,bool implicitWrite,
    Action<string,string,string[],object?[]>? insert,Func<string,string,IReadOnlyList<QueryResult>>? execute,Func<string>? currentUser,
    Func<ProcedureMutation,int>? mutate,Action? rollback=null,int resultLimit=64):IProcedureOutput,ISqlProcedureWriteControl,IDisposable{
    private readonly List<QueryResult> results=[];
    private bool disposed;
    private bool suppressRowCountNotification;
    internal int Count=>this.results.Count;
    internal int RowsWritten{get;private set;}
    internal void Add(QueryResult result){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.results.Count>=resultLimit){throw new SqlQueryException("Procedure result limit exceeded.",40515);}
        this.results.Add(result);
    }
    internal IReadOnlyList<QueryResult> Complete(){
        if(this.results.Count!=0){return this.results;}
        return [new([],[],0){SuppressRowCountNotification=this.suppressRowCountNotification}];
    }
    public void SuppressRowCountNotification(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        this.suppressRowCountNotification=true;
    }
    public SqlProcedureError? Error=>session.CaughtProcedureError;
    public decimal? LastIdentity=>session.LastIdentity;
    public short TransactionState=>implicitWrite?(short)0:(short)session.TransactionState;
    public string CurrentUser=>currentUser?.Invoke()??throw new SqlQueryException("The procedure cannot read the SQL database user.",40515);
    public IDisposable EnterTry()=>session.EnterProcedureTry();
    public IDisposable EnterCatch(SqlQueryException error,int statementLine)=>session.EnterProcedureCatch(error,procedure,statementLine,error.ProcedureState??1);
    public void Execute(string schema,string name){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        cancellation.ThrowIfCancellationRequested();
        if(execute is null){throw new SqlQueryException("The procedure cannot execute imported SQL routines.",40515);}
        foreach(var result in execute(schema,name)){
            if(result.Information is{} message){this.Print(message);}
        }
    }
    public void Insert(string schema,string table,string[] columns,object?[] values){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        cancellation.ThrowIfCancellationRequested();
        if(insert is null){throw new SqlQueryException("The procedure is read only.",229);}
        insert(schema,table,columns,values);
    }
    public int DeleteWhere<TRow>(string schema,string table,Func<TRow,bool> predicate){
        ArgumentNullException.ThrowIfNull(predicate);
        return this.Mutate(new(schema,table,typeof(TRow),row=>predicate((TRow)row)));
    }
    public int UpdateWhere<TRow,TValue>(string schema,string table,string property,Func<TRow,bool> predicate,Func<TRow,TValue> value){
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(value);
        return this.Mutate(new(schema,table,typeof(TRow),row=>predicate((TRow)row),[(property,row=>value((TRow)row))]));
    }
    private int Mutate(ProcedureMutation mutation){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        cancellation.ThrowIfCancellationRequested();
        if(mutate is null){throw new SqlQueryException("The procedure is read only.",229);}
        return mutate(mutation);
    }
    public void RollbackTransaction(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(rollback is null){throw new SqlQueryException("This procedure cannot roll back a transaction.",40515);}
        rollback();
    }
    public T? AssignWithAnsiWarningsOff<T>(Func<T?> convert,int errorNumber,int errorState,int statementLine) where T:struct{
        ObjectDisposedException.ThrowIf(this.disposed,this);
        try{return convert();}
        catch(Exception error) when(error is OverflowException or SqlQueryException{Number:220 or 232 or 237 or 242 or 8115}
            or SqlServer.Functions.SqlFunctionException{Number:220 or 232 or 237 or 242 or 8115}){
            if(session.ArithAbort){throw new SqlQueryException(error.Message,errorNumber,statementLine){ProcedureState=errorState};}
            this.Print("Arithmetic overflow occurred.");
            return null;
        }
    }
    public void Print(string? text){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        cancellation.ThrowIfCancellationRequested();
        if(this.results.Count>=resultLimit){throw new SqlQueryException("Procedure result limit exceeded.",40515);}
        this.results.Add(QueryResult.Message(string.IsNullOrEmpty(text)?" ":text));
    }
    public void Write<TRow>(ResultSet<TRow> result){
        ArgumentNullException.ThrowIfNull(result);
        if(result.Columns is{} described){
            this.Write(described,result.ReadValues(storage),result.SuppressRowCountNotification);
            return;
        }
        if(AuthorProcedure.IsValueRow(typeof(TRow))){throw new InvalidDataException("A procedure result of plain values needs its columns. Use ResultSet.Of.");}
        var columns=AuthorProcedure.Shape(typeof(TRow));
        var properties=columns.Select(column=>typeof(TRow).GetProperty(column.Name)!).ToArray();
        this.Write(columns,result.ReadRows(storage).Select(row=>properties.Select(property=>property.GetValue(row)).ToArray()),result.SuppressRowCountNotification);
    }
    public void Write(ResultSet result){
        ArgumentNullException.ThrowIfNull(result);
        this.Write(result.Columns,result.Rows,false);
    }
    private void Write(IReadOnlyList<ResultColumn> described,IEnumerable<object?[]> source,bool quiet){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.results.Count>=resultLimit||described.Count is <1 or >1024){throw new SqlQueryException("Procedure result limit exceeded.",40515);}
        var types=described.Select(column=>column.SqlType??ComparisonHost.ToSqlType(AuthorProcedure.SqlTypeOf(column.Type,column.IsNullable))).ToArray();
        var columns=described.Select((column,index)=>new ColumnMetadata(column.Name,types[index].ClrType,types[index].Name,
            column.IsNullable,false,index,types[index].Length,types[index].Precision,types[index].Scale,types[index].Collation)).ToArray();
        TdsPacketWriter.ValidateMetadata(columns);
        this.RowsWritten=0;
        ExceptionDispatchInfo? failure=null;
        this.results.Add(new(columns,SqlQueryResult.StoreRows(storage,session.TryCatchDepth>0?UntilFailure():Rows()),-1){
            StatementKind=SqlCommandKind.Select,
            SuppressRowCountNotification=this.suppressRowCountNotification||quiet,
            IsInterrupted=failure is not null
        });
        failure?.Throw();
        // TRY の中では、途中でエラーになっても、列の見出しとそこまでの行が先に返る。
        IEnumerable<object?[]> UntilFailure(){
            using var rows=Rows().GetEnumerator();
            while(true){
                try{if(!rows.MoveNext()){yield break;}}
                catch(Exception error) when(error is not OperationCanceledException){failure=ExceptionDispatchInfo.Capture(error);}
                if(failure is not null){yield break;}
                yield return rows.Current;
            }
        }
        IEnumerable<object?[]> Rows(){
            foreach(var row in source){
                cancellation.ThrowIfCancellationRequested();
                TdsPacketWriter.ValidateRow(row,columns.Length);
                var converted=new object?[row.Length];
                for(var i=0;i<row.Length;i++){
                    var value=SqlScalarConversion.Assign(row[i],types[i]);
                    if(value is null&&!columns[i].IsNullable){throw new InvalidDataException("A procedure result column is not nullable.");}
                    converted[i]=value;
                }
                this.RowsWritten++;
                yield return converted;
            }
        }
    }
    public void Dispose()=>this.disposed=true;
}

internal sealed record ProcedureMutation(string Schema,string Table,Type RowType,Func<object,bool> Predicate,
    IReadOnlyList<(string Property,Func<object,object?> Value)>? Assignments=null);
