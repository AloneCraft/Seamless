using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using ParameterModifier=Microsoft.SqlServer.TransactSql.ScriptDom.ParameterModifier;

namespace Seamless.Database.SqlServer;

// 公開 C# には構文の種類と値だけを残す。発行時は許可した構文ノードだけから生成する。
internal sealed partial record SqlServerTransactionalProcedure(SqlServerTransactionalProcedure.Node[] Body,int[] SourceLines,bool ExecuteAsOwner=false,int LeadingLines=0){
    internal sealed record Node(string Kind,SortedDictionary<string,JsonElement> Members);

    private static readonly IReadOnlyDictionary<string,Type> Nodes=new[]{
        typeof(AssignmentSetClause),typeof(BeginEndAtomicBlockStatement),typeof(BeginEndBlockStatement),typeof(BeginTransactionStatement),typeof(BinaryExpression),
        typeof(BooleanBinaryExpression),typeof(BooleanComparisonExpression),typeof(BooleanIsNullExpression),typeof(BooleanNotExpression),typeof(BooleanParenthesisExpression),typeof(CastCall),
        typeof(CheckpointStatement),typeof(CloseCursorStatement),
        typeof(CoalesceExpression),typeof(ColumnDefinition),typeof(ColumnDefinitionBase),typeof(ColumnReferenceExpression),typeof(ColumnWithSortOrder),
        typeof(CommitTransactionStatement),typeof(CommonTableExpression),typeof(ConvertCall),typeof(CreateTableStatement),
        typeof(CursorDefinition),typeof(CursorId),typeof(DeallocateCursorStatement),typeof(DeclareCursorStatement),
        typeof(DeclareTableVariableBody),typeof(DeclareTableVariableStatement),typeof(DeclareVariableElement),
        typeof(DeclareVariableStatement),typeof(DeleteSpecification),typeof(DeleteStatement),typeof(ExecutableProcedureReference),
        typeof(ExecuteAsStatement),typeof(ExecuteContext),typeof(ExecuteParameter),typeof(ExecuteSpecification),typeof(ExecuteStatement),
        typeof(ExistsPredicate),typeof(ExpressionGroupingSpecification),typeof(ExpressionWithSortOrder),typeof(FetchCursorStatement),typeof(FetchType),
        typeof(FromClause),typeof(FullTextTableReference),typeof(FunctionCall),typeof(GlobalVariableExpression),typeof(GroupByClause),typeof(Identifier),typeof(IdentifierAtomicBlockOption),
        typeof(IdentifierLiteral),typeof(IdentifierOrValueExpression),typeof(IdentityOptions),
        typeof(IfStatement),typeof(InPredicate),typeof(InsertSpecification),typeof(InsertStatement),typeof(IntegerLiteral),typeof(JsonForClause),typeof(JsonForClauseOption),
        typeof(LeftFunctionCall),typeof(LikePredicate),typeof(LiteralAtomicBlockOption),
        typeof(MaxLiteral),typeof(MultiPartIdentifier),typeof(MultiPartIdentifierCallTarget),typeof(NamedTableReference),typeof(NextValueForExpression),
        typeof(NullLiteral),typeof(NullableConstraintDefinition),typeof(NumericLiteral),typeof(OpenCursorStatement),typeof(OpenJsonTableReference),
        typeof(OrderByClause),typeof(OutputIntoClause),
        typeof(ParenthesisExpression),typeof(PredicateSetStatement),typeof(PrintStatement),typeof(ProcedureReference),
        typeof(ProcedureReferenceName),typeof(QualifiedJoin),typeof(QueryDerivedTable),typeof(QuerySpecification),
        typeof(RaiseErrorStatement),typeof(ReturnStatement),typeof(RevertStatement),typeof(RollbackTransactionStatement),typeof(RowValue),typeof(ScalarSubquery),typeof(SchemaDeclarationItemOpenjson),
        typeof(SchemaObjectName),typeof(SearchedCaseExpression),typeof(SearchedWhenClause),
        typeof(SelectInsertSource),typeof(SelectScalarExpression),typeof(SelectSetVariable),typeof(SelectStarExpression),typeof(SelectStatement),typeof(SetVariableStatement),
        typeof(SetIdentityInsertStatement),typeof(SimpleCaseExpression),typeof(SimpleWhenClause),typeof(SqlDataTypeReference),typeof(StatementList),typeof(StatisticsOption),typeof(StringLiteral),
        typeof(TableDefinition),typeof(TableHint),typeof(TemporalClause),typeof(ThrowStatement),typeof(TopRowFilter),
        typeof(TruncateTableStatement),typeof(TryCatchStatement),typeof(UnaryExpression),typeof(UniqueConstraintDefinition),typeof(UpdateSpecification),typeof(UpdateStatement),
        typeof(UpdateStatisticsStatement),typeof(UserDataTypeReference),typeof(ValuesInsertSource),typeof(VariableReference),typeof(VariableTableReference),typeof(WhereClause),typeof(WhileStatement),typeof(WithCtesAndXmlNamespaces)
    }.ToDictionary(static type=>type.Name,StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string,Type> ConfigurationNodes=new[]{
        typeof(CreateFunctionStatement),typeof(CreateProcedureStatement),typeof(CursorOption),typeof(ExecuteAsClause),typeof(ExecuteAsFunctionOption),
        typeof(ExecuteAsProcedureOption),typeof(GeneralSetCommand),typeof(InlineDerivedTable),typeof(InsertMergeAction),typeof(MergeActionClause),
        typeof(MergeSpecification),typeof(MergeStatement),typeof(ProcedureParameter),typeof(ScalarFunctionReturnType),typeof(SetCommandStatement),typeof(UpdateMergeAction),
        typeof(AlterDatabaseAddFileGroupStatement),typeof(AlterDatabaseAddFileStatement),typeof(AlterDatabaseSetStatement),
        typeof(AlterTableAddTableElementStatement),typeof(AlterTableDropTableElement),typeof(AlterTableDropTableElementStatement),typeof(AlterTableSetStatement),
        typeof(CreateTypeTableStatement),typeof(DropProcedureStatement),typeof(DropTableStatement),typeof(DropTypeStatement),typeof(DurabilityTableOption),
        typeof(ExecutableStringList),typeof(FileDeclaration),typeof(FileNameFileDeclarationOption),typeof(IndexDefinition),typeof(IndexType),
        typeof(MemoryOptimizedTableOption),typeof(NameFileDeclarationOption),typeof(OnOffDatabaseOption),typeof(ProcedureOption),
        typeof(SystemTimePeriodDefinition),typeof(SystemVersioningTableOption)
    }.ToDictionary(static type=>type.Name,StringComparer.Ordinal);

    private static readonly (string Name,string Type)[] ShipParameters=[
        ("@SalesOrderID","int"),("@ShipDate","datetime2(7)"),("@Comment","nvarchar(128)"),
        ("@Status","tinyint"),("@TaxRate","smallmoney"),("@Freight","money"),("@CarrierTrackingNumber","nvarchar(25)")
    ];
    private static readonly (string Name,string Type)[] WebsiteOrderParameters=[
        ("@Orders","[Website].[OrderList] READONLY"),("@OrderLines","[Website].[OrderLineList] READONLY"),
        ("@OrdersCreatedByPersonID","int"),("@SalespersonPersonID","int")
    ];
    private static readonly (string Name,string Type)[] WebsiteInvoiceParameters=[
        ("@OrdersToInvoice","[Website].[OrderIDList] READONLY"),("@PackedByPersonID","int"),("@InvoicedByPersonID","int")
    ];

    private static readonly IReadOnlyDictionary<Type,Dictionary<string,PropertyInfo>> Members=Nodes.Values.Concat(ConfigurationNodes.Values).ToDictionary(
        static type=>type,static type=>type.GetProperties(BindingFlags.Public|BindingFlags.Instance)
            .Where(property=>property.DeclaringType!=typeof(TSqlFragment)&&property.GetIndexParameters().Length==0&&
                (property.SetMethod?.IsPublic==true||ItemType(property.PropertyType) is not null)&&
                // 組み込み型名は SqlDataTypeOption にあり、Name は同じ型の表記だけを持つ。
                (type!=typeof(SqlDataTypeReference)||property.Name!=nameof(SqlDataTypeReference.Name)))
            .OrderBy(static property=>property.Name,StringComparer.Ordinal)
            .ToDictionary(static property=>property.Name,StringComparer.Ordinal));

    internal static SqlServerTransactionalProcedure? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        var search=IsJsonSearch(routine.SchemaName,routine.Name);
        var fullText=IsFullTextSearch(routine.SchemaName,routine.Name);
        var simulation=IsSimulationPopulation(routine.SchemaName,routine.Name);
        var tracking=IsOrderTracking(routine.SchemaName,routine.Name);
        var appendTracking=IsOrderTrackingAppend(routine.SchemaName,routine.Name);
        var vehicle=IsVehicleTemperature(routine.SchemaName,routine.Name);
        var temporal=IsEmployeeAsOf(routine.SchemaName,routine.Name);
        var temporalWrite=IsTemporalWrite(routine.SchemaName,routine.Name);
        var nativeShip=IsNativeShipInfo(routine.SchemaName,routine.Name);
        var salesOrder=IsSalesOrderInsert(routine.SchemaName,routine.Name);
        var nativeSalesOrder=salesOrder&&routine.Name=="usp_InsertSalesOrder_inmem";
        var shipWrapper=IsShipInfoWrapper(routine.SchemaName,routine.Name);
        var demoReset=IsDemoReset(routine.SchemaName,routine.Name);
        var demoSeed=IsDemoSeed(routine.SchemaName,routine.Name);
        var coldRoom=IsColdRoomTemperature(routine.SchemaName,routine.Name);
        var websiteOrder=WebsiteOrderSequence(routine.SchemaName,routine.Name) is not null;
        var owner=search&&!string.Equals(routine.Name,"SearchForPeople",StringComparison.Ordinal)||IsLogonRoutine(routine.SchemaName,routine.Name)
            ||vehicle||coldRoom||websiteOrder;
        if(fullText){
            if(FullTextDefaults(procedure) is null||
                procedure.Options is not [ExecuteAsProcedureOption{ExecuteAs.ExecuteAsOption:ExecuteAsOption.Caller}]){
                return null;
            }
        }else if(temporal){
            if(procedure.Parameters is not [{VariableName.Value:"@asOf",Value:NullLiteral}]){return null;}
        }else if(temporalWrite){
            if(procedure.Parameters is not [{VariableName.Value:"@BusinessEntityID",Value:null},..]||
                procedure.Parameters.Skip(1).Any(static parameter=>parameter.Value is not (NullLiteral or IntegerLiteral))){
                return null;
            }
        }else if(shipWrapper){
            if(!procedure.Parameters.Select(static parameter=>parameter.VariableName.Value).SequenceEqual(ShipParameters.Select(static parameter=>parameter.Name))
                ||procedure.Parameters is not [{Value:null},{Value:NullLiteral},{Value:NullLiteral},{Value:null},
                    {Value:IntegerLiteral{Value:var taxRate}},{Value:null},{Value:null}]||!int.TryParse(taxRate,out _)){return null;}
        }else if(demoSeed){
            if(procedure.Parameters is not [{VariableName.Value:"@items_per_order",Value:IntegerLiteral{Value:var items}}]
                ||!int.TryParse(items,out _)){return null;}
        }else if(salesOrder){
            if(SalesOrderDefaults(procedure,nativeSalesOrder) is null){return null;}
        }else if(coldRoom){
            if(procedure.Parameters is not [var parameter]||!IsWebsiteTableParameter(routine.SchemaName,routine.Name,parameter)){return null;}
        }else if(websiteOrder){
            if(!IsWebsiteOrderSignature(routine.Name,procedure)){return null;}
        }else if(procedure.Parameters.Any(static parameter=>parameter.Value is not null)){return null;}
        if(nativeShip||nativeSalesOrder){
            if(procedure.Options.Count!=2||!procedure.Options.Any(static option=>option.OptionKind==ProcedureOptionKind.NativeCompilation)
                ||!procedure.Options.Any(static option=>option.OptionKind==ProcedureOptionKind.SchemaBinding)){return null;}
        }else if(owner){
            if(routine.OwnerName!="dbo"||procedure.Options is not [ExecuteAsProcedureOption{ExecuteAs.ExecuteAsOption:ExecuteAsOption.Owner}]){
                return null;
            }
        }else if(!fullText&&procedure.Options.Count!=0){return null;}
        if(!search&&!owner&&!fullText&&!simulation&&!tracking&&!appendTracking&&!temporal&&!temporalWrite&&!nativeShip&&!shipWrapper&&!demoReset&&!demoSeed&&!salesOrder
            &&!IsTpcRoutine(routine.SchemaName,routine.Name)||
            !MatchesBody(procedure.StatementList,routine.SchemaName,routine.Name,owner)){
            return null;
        }
        try{
            var program=Capture(procedure,out _) with{ExecuteAsOwner=owner};
            if(program.HasUnsupportedNodes(simulation,appendTracking,vehicle,temporal,nativeShip||nativeSalesOrder,
                CallsNativeShipInfo(routine.SchemaName,routine.Name),demoReset,demoSeed,coldRoom||salesOrder||websiteOrder,websiteOrder)){return null;}
            var rebuilt=program.Restore();
            return SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,rebuilt,null)?program:null;
        }catch(NotSupportedException){return null;}
    }

    private static readonly NativeParameter[] FullTextJsonParameters=[
        new("SearchText","System.String",true){SqlServerName="@SearchText",SqlServerType="nvarchar(1000)"},
        new("MaximumRowsToReturn","System.Int32",true){SqlServerName="@MaximumRowsToReturn",SqlServerType="int"}
    ];

    internal static SqlServerTransactionalProcedure? ReadFullTextJson(string name,ProcedureStatementBody procedure){
        var owner=name is not ("SearchForPeople" or "SearchForSuppliers");
        if(!IsJsonSearch("Website",name)||procedure.Parameters is not[
                {VariableName.Value:"@SearchText",Modifier:ParameterModifier.None,Value:null,Nullable:null,DataType:SqlDataTypeReference{
                    SqlDataTypeOption:SqlDataTypeOption.NVarChar,Parameters:[IntegerLiteral{Value:"1000"}]}},
                {VariableName.Value:"@MaximumRowsToReturn"} limit]
            ||!IsInt(limit)||(owner
                ?procedure.Options is not [ExecuteAsProcedureOption{ExecuteAs.ExecuteAsOption:ExecuteAsOption.Owner}]
                :procedure.Options.Count!=0)
            ||!MatchesBody(procedure.StatementList,"Website",name,owner)||!HasFreeTextSearch(procedure.StatementList)){
            return null;
        }
        try{
            var operation=Capture(procedure,out _) with{ExecuteAsOwner=owner};
            return SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,operation.Restore(),null)?operation:null;
        }catch(NotSupportedException){return null;}
    }

    internal string ToFullTextJsonSql(string name)=>this.ToSql("Website",name,FullTextJsonParameters,fullTextJson:true);

    internal string ToSql(string schema,string name,IReadOnlyList<NativeParameter> parameters)=>IsDiagramProcedure(schema,name)
        ?this.ToDiagramSql(name,parameters):this.ToSql(schema,name,parameters,fullTextJson:false);
    private string ToSql(string schema,string name,IReadOnlyList<NativeParameter> parameters,bool fullTextJson){
        var fullText=IsFullTextSearch(schema,name);
        var simulation=IsSimulationPopulation(schema,name);
        var tracking=IsOrderTracking(schema,name);
        var appendTracking=IsOrderTrackingAppend(schema,name);
        var vehicle=IsVehicleTemperature(schema,name);
        var temporal=IsEmployeeAsOf(schema,name);
        var temporalWrite=IsTemporalWrite(schema,name);
        var nativeShip=IsNativeShipInfo(schema,name);
        var salesOrder=IsSalesOrderInsert(schema,name);
        var nativeSalesOrder=salesOrder&&name=="usp_InsertSalesOrder_inmem";
        var shipWrapper=IsShipInfoWrapper(schema,name);
        var demoReset=IsDemoReset(schema,name);
        var demoSeed=IsDemoSeed(schema,name);
        var coldRoom=IsColdRoomTemperature(schema,name);
        var websiteOrder=WebsiteOrderSequence(schema,name) is not null;
        var valid=fullText
            ?!this.ExecuteAsOwner&&parameters is [
                {SqlServerName:"@searchString",SqlServerType:"nvarchar(1000)",DefaultValue:null},
                {SqlServerName:"@useInflectional",SqlServerType:"bit",DefaultValue.Value:bool},
                {SqlServerName:"@useThesaurus",SqlServerType:"bit",DefaultValue.Value:bool},
                {SqlServerName:"@language",SqlServerType:"int",DefaultValue.Value:int}]
            :IsJsonSearch(schema,name)
            ?this.ExecuteAsOwner==(name!="SearchForPeople"&&(!fullTextJson||name!="SearchForSuppliers"))&&
                parameters.Select(static parameter=>(parameter.SqlServerName,parameter.SqlServerType))
                    .SequenceEqual([("@SearchText","nvarchar(1000)"),("@MaximumRowsToReturn","int")])
            :simulation
            ?!this.ExecuteAsOwner&&parameters.Select(static parameter=>(parameter.SqlServerName,parameter.SqlServerType))
                .SequenceEqual([("@AverageNumberOfCustomerOrdersPerDay","int"),("@SaturdayPercentageOfNormalWorkDay","int"),
                    ("@SundayPercentageOfNormalWorkDay","int"),("@IsSilentMode","bit"),("@AreDatesPrinted","bit")])
            :tracking
            ?!this.ExecuteAsOwner&&(name=="uspGetOrderTrackingBySalesOrderID"
                ?parameters is [{SqlServerName:"@SalesOrderID",SqlServerType:"int"}]
                :parameters is [{SqlServerName:"@CarrierTrackingNumber",SqlServerType:"nvarchar(25)"}])
            :appendTracking
            ?!this.ExecuteAsOwner&&parameters is [{SqlServerName:"@SalesOrderID",SqlServerType:"int"},
                {SqlServerName:"@TrackingEventID",SqlServerType:"int"},{SqlServerName:"@EventDetails",SqlServerType:"nvarchar(2000)"}]
            :vehicle
            ?this.ExecuteAsOwner&&parameters is [{SqlServerName:"@FullSensorDataArray",SqlServerType:"nvarchar(1000)"}]
            :coldRoom
            ?this.ExecuteAsOwner&&parameters is [{SqlServerName:"@SensorReadings",SqlServerType:"[Website].[SensorDataList] READONLY"}]
            :websiteOrder
            ?this.ExecuteAsOwner&&parameters.Select(static parameter=>(parameter.SqlServerName,parameter.SqlServerType))
                .SequenceEqual((IsWebsiteInvoice(schema,name)?WebsiteInvoiceParameters:WebsiteOrderParameters)
                    .Select(static parameter=>((string?)parameter.Name,(string?)parameter.Type)))
            :temporal
            ?!this.ExecuteAsOwner&&parameters is [{SqlServerName:"@asOf",SqlServerType:"datetime2(7)",DefaultValue.Value:null}]
            :temporalWrite
            ?!this.ExecuteAsOwner&&TemporalWriteSignature(name,parameters)
            :nativeShip||shipWrapper
            ?!this.ExecuteAsOwner&&parameters.Select(static parameter=>(parameter.SqlServerName,parameter.SqlServerType))
                .SequenceEqual(ShipParameters.Select(static parameter=>((string?)parameter.Name,(string?)parameter.Type)))
                &&(!shipWrapper||parameters is [{DefaultValue:null},{DefaultValue.Value:null},{DefaultValue.Value:null},
                    {DefaultValue:null},{DefaultValue.Value:int},{DefaultValue:null},{DefaultValue:null}])
            :demoReset
            ?!this.ExecuteAsOwner&&parameters.Count==0
            :demoSeed
            ?!this.ExecuteAsOwner&&parameters is [{SqlServerName:"@items_per_order",SqlServerType:"int",DefaultValue.Value:int}]
            :salesOrder
            ?!this.ExecuteAsOwner&&SalesOrderSignature(parameters,nativeSalesOrder)
            :this.ExecuteAsOwner
            ?parameters.Select(static parameter=>(parameter.SqlServerName,parameter.SqlServerType)).SequenceEqual(
                !IsLogonRoutine(schema,name)?[]:
                name=="ChangePassword"?[("@PersonID","int"),("@OldPassword","nvarchar(40)"),("@NewPassword","nvarchar(40)")]:
                [("@PersonID","int"),("@LogonName","nvarchar(50)"),("@InitialPassword","nvarchar(40)")])
            :IsTpcRoutine(schema,name)&&parameters.All(static parameter=>
                parameter.SqlServerName is{} variable&&Regex.IsMatch(variable,@"\A@[A-Za-z_][A-Za-z0-9_$]*\z")&&
                parameter.SqlServerType is{} type&&Regex.IsMatch(type,@"\A(?:int|char\([1-9][0-9]*\)|numeric\([1-9][0-9]*,[0-9]+\)|datetime2\([0-7]\))\z"));
        if(!valid||fullTextJson&&!IsJsonSearch(schema,name)||parameters.Count==0&&!demoReset
            ||!fullText&&!temporal&&!temporalWrite&&!shipWrapper&&!demoSeed&&!salesOrder&&parameters.Any(static parameter=>parameter.DefaultValue is not null)
            ||!salesOrder&&parameters.Any(static parameter=>parameter.IsOutput)
            ||this.LeadingLines is <0 or >10000){
            throw Invalid("手続きの名前または引数が対応範囲外です。");
        }
        var signature=string.Join(", ",parameters.Select(static parameter=>parameter.SqlServerName+" "+parameter.SqlServerType+Default(parameter)
            +(parameter.IsOutput?" OUTPUT":"")));
        var restoredBody=this.Restore();
        if(!MatchesBody(restoredBody,schema,name,this.ExecuteAsOwner)||fullTextJson&&!HasFreeTextSearch(restoredBody)||this.HasUnsupportedNodes(
            simulation,appendTracking,vehicle,temporal,nativeShip||nativeSalesOrder,CallsNativeShipInfo(schema,name),demoReset,demoSeed,
            coldRoom||salesOrder||websiteOrder,websiteOrder)){
            throw Invalid("手続きの本体が、この SQL Server の操作に対応していません。");
        }
        var options=fullText?" WITH EXECUTE AS CALLER":nativeShip||nativeSalesOrder?" WITH NATIVE_COMPILATION, SCHEMABINDING":
            this.ExecuteAsOwner?" WITH EXECUTE AS OWNER":"";
        var header=$"CREATE PROCEDURE {SqlServerSchemaScript.Quote(schema)}.{SqlServerSchemaScript.Quote(name)} {signature}{options} AS";
        return this.RenderProcedure(header,restoredBody,procedure=>procedure.Parameters.Count==parameters.Count
            &&(!coldRoom||IsWebsiteTableParameter(schema,name,procedure.Parameters[0]))
            &&(!websiteOrder||IsWebsiteOrderSignature(name,procedure))
            &&(!salesOrder||SalesOrderDefaults(procedure,nativeSalesOrder) is not null));
    }

    private string RenderProcedure(string header,StatementList restoredBody,Func<ProcedureStatementBody,bool> validSignature){
        var formatter=new Sql180ScriptGenerator();
        formatter.GenerateScript(restoredBody,out var body);
        var sql=header+"\n"+body;
        var procedure=Parse(sql);
        var parsed=Capture(procedure,out var offsets);
        if(!validSignature(procedure)||!SameShape(parsed)){
            throw Invalid("再構成した SQL の構文が公開 C# の定義と一致しません。");
        }
        var aligned=new string('\n',this.LeadingLines)+WithSourceLines(procedure.ScriptTokenStream,offsets);
        var restored=Capture(Parse(aligned),out _);
        if(!SameShape(restored)||!this.SourceLines.SequenceEqual(restored.SourceLines)||this.LeadingLines!=restored.LeadingLines){
            throw Invalid("エラー報告に使われる元の行番号を復元できません。");
        }
        return aligned;

        bool SameShape(SqlServerTransactionalProcedure other)=>
            JsonElement.DeepEquals(JsonSerializer.SerializeToElement(other.Body),JsonSerializer.SerializeToElement(this.Body));
    }

    private static string Default(NativeParameter parameter)=>parameter.DefaultValue switch{
        {Value:null}=>" = NULL",
        {Value:bool boolean}=>boolean?" = 1":" = 0",
        {Value:short number}=>" = "+number.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
        {Value:int number}=>" = "+number.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
        _=>"",
    };

    private static bool HasFreeTextSearch(StatementList body){
        var reader=new FreeTextReferences();
        body.Accept(reader);
        return reader.References is [{FullTextFunctionType:FullTextFunctionType.FreeText,
            SearchCondition:VariableReference{Name:"@SearchText"},TopN:VariableReference{Name:"@MaximumRowsToReturn"},Columns.Count:1}];
    }

    private sealed class FreeTextReferences:TSqlFragmentVisitor{
        internal List<FullTextTableReference> References{get;}=[];
        public override void ExplicitVisit(FullTextTableReference node)=>this.References.Add(node);
    }

    private static bool IsTpcRoutine(string schema,string name)=>schema=="dbo"&&name is "delivery" or "neword" or "ostat" or "payment";
    private static bool IsLogonRoutine(string schema,string name)=>schema=="Website"&&name is "ActivateWebsiteLogon" or "ChangePassword";
    internal static bool IsJsonSearch(string schema,string name)=>schema=="Website"&&name is
        "SearchForStockItems" or "SearchForStockItemsByTags" or "SearchForCustomers" or "SearchForSuppliers" or "SearchForPeople";
    internal static bool IsFullTextSearch(string schema,string name)=>schema=="dbo"&&name=="uspSearchCandidateResumes";
    internal static bool IsSimulationPopulation(string schema,string name)=>schema=="DataLoadSimulation"&&name=="PopulateDataToCurrentDate";
    internal static bool IsOrderTracking(string schema,string name)=>schema=="dbo"&&
        name is "uspGetOrderTrackingByTrackingNumber" or "uspGetOrderTrackingBySalesOrderID";
    internal static bool IsOrderTrackingAppend(string schema,string name)=>schema=="dbo"&&name=="uspAddOrderTrackingEvent";

    private static bool IsVehicleTemperature(string schema,string name)=>schema=="Website"&&name=="RecordVehicleTemperature";
    internal static bool IsColdRoomTemperature(string schema,string name)=>schema=="Website"&&name=="RecordColdRoomTemperatures";
    internal static bool IsWebsiteOrderInsert(string schema,string name)=>schema=="Website"&&name=="InsertCustomerOrders";
    private static bool IsWebsiteInvoice(string schema,string name)=>schema=="Website"&&name=="InvoiceCustomerOrders";
    internal static string? WebsiteOrderSequence(string schema,string name)=>
        IsWebsiteOrderInsert(schema,name)?"OrderID":IsWebsiteInvoice(schema,name)?"InvoiceID":null;
    internal static string[] WebsiteOrderTableTypes(string schema,string name)=>
        IsWebsiteOrderInsert(schema,name)?["OrderList","OrderLineList"]:IsWebsiteInvoice(schema,name)?["OrderIDList"]:[];
    private static string? WebsiteTableType(string schema,string name,string parameter)=>
        IsColdRoomTemperature(schema,name)&&parameter=="@SensorReadings"?"SensorDataList":
        IsWebsiteOrderInsert(schema,name)?parameter switch{"@Orders"=>"OrderList","@OrderLines"=>"OrderLineList",_=>null}:
        IsWebsiteInvoice(schema,name)&&parameter=="@OrdersToInvoice"?"OrderIDList":null;
    internal static string? WebsiteTableParameterSqlType(string schema,string name,string parameter)=>
        WebsiteTableType(schema,name,parameter) is{} type?"[Website]."+SqlServerSchemaScript.Quote(type)+" READONLY":null;
    internal static bool IsWebsiteTableParameter(string schema,string name,ProcedureParameter parameter)=>parameter is {
        Modifier:ParameterModifier.ReadOnly,Value:null,Nullable:null,IsVarying:false,
        DataType:UserDataTypeReference{Name.Identifiers:[{Value:"Website"},var type],Parameters.Count:0}
    }&&type.Value==WebsiteTableType(schema,name,parameter.VariableName.Value);
    private static bool IsWebsiteOrderSignature(string name,ProcedureStatementBody procedure)=>name=="InvoiceCustomerOrders"
        ?procedure.Parameters is [{VariableName.Value:"@OrdersToInvoice"} orders,{VariableName.Value:"@PackedByPersonID"} packer,
            {VariableName.Value:"@InvoicedByPersonID"} invoice]
            &&IsWebsiteTableParameter("Website",name,orders)&&IsInt(packer)&&IsInt(invoice)
        :procedure.Parameters is [{VariableName.Value:"@Orders"} ordersToCreate,{VariableName.Value:"@OrderLines"} lines,
            {VariableName.Value:"@OrdersCreatedByPersonID"} creator,{VariableName.Value:"@SalespersonPersonID"} seller]
            &&IsWebsiteTableParameter("Website",name,ordersToCreate)&&IsWebsiteTableParameter("Website",name,lines)&&IsInt(creator)&&IsInt(seller);
    private static bool IsInt(ProcedureParameter parameter)=>parameter is{
        Modifier:ParameterModifier.None,Value:null,Nullable:null,IsVarying:false,
        DataType:SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Int,Parameters.Count:0}
    };
    internal static bool IsEmployeeAsOf(string schema,string name)=>schema=="HumanResources"&&name=="sp_GetEmployee_Person_Info_AsOf";
    internal static bool IsNativeShipInfo(string schema,string name)=>schema=="Sales"&&name=="usp_UpdateSalesOrderShipInfo_native";
    internal static bool IsSalesOrderInsert(string schema,string name)=>schema=="Sales"&&name is "usp_InsertSalesOrder_ondisk" or "usp_InsertSalesOrder_inmem";
    internal static string SalesOrderTableType(bool native)=>native?"SalesOrderDetailType_inmem":"SalesOrderDetailType_ondisk";
    private static readonly (string Name,string Type,bool NativeNotNull)[] SalesOrderParameters=[
        ("@SalesOrderID","int",false),("@DueDate","datetime2(7)",true),("@CustomerID","int",true),
        ("@BillToAddressID","int",true),("@ShipToAddressID","int",true),("@ShipMethodID","int",true),
        ("@SalesOrderDetails","",false),("@Status","tinyint",true),("@OnlineOrderFlag","bit",true),
        ("@PurchaseOrderNumber","nvarchar(25)",false),("@AccountNumber","nvarchar(15)",false),("@SalesPersonID","int",true),
        ("@TerritoryID","int",false),("@CreditCardID","int",false),("@CreditCardApprovalCode","varchar(15)",false),
        ("@CurrencyRateID","int",false),("@Comment","nvarchar(128)",false)
    ];

    internal static string[] SalesOrderSqlTypes(bool native)=>SalesOrderParameters.Select((parameter,index)=>index==6
        ?"[Sales]."+SqlServerSchemaScript.Quote(SalesOrderTableType(native))+" READONLY"
        :parameter.Type+(native&&parameter.NativeNotNull?" NOT NULL":"")).ToArray();

    internal static string?[]? SalesOrderDefaults(ProcedureStatementBody procedure,bool native){
        if(procedure.Parameters.Count!=SalesOrderParameters.Length){return null;}
        var defaults=new string?[SalesOrderParameters.Length];
        var formatter=new Sql180ScriptGenerator();
        for(var index=0;index<SalesOrderParameters.Length;index++){
            var (name,type,notNull)=SalesOrderParameters[index];
            var parameter=procedure.Parameters[index];
            var modifier=index==0?ParameterModifier.Output:index==6?ParameterModifier.ReadOnly:ParameterModifier.None;
            if(parameter.VariableName.Value!=name||parameter.Modifier!=modifier||parameter.IsVarying
                ||(native&&notNull?parameter.Nullable is not{Nullable:false}:parameter.Nullable is not null)){return null;}
            if(index==6){
                if(parameter.DataType is not UserDataTypeReference{Name.Identifiers:[{Value:"Sales"},var member],Parameters.Count:0}
                    ||member.Value!=SalesOrderTableType(native)){return null;}
            }else{
                formatter.GenerateScript(parameter.DataType,out var declaredType);
                if(parameter.DataType is not SqlDataTypeReference||
                    !string.Equals(declaredType.Replace(" ","",StringComparison.Ordinal),type,StringComparison.OrdinalIgnoreCase)){return null;}
            }
            var value=parameter.Value;
            if(index<7&&value is null){continue;}
            defaults[index]=(index,value) switch{
                (7,IntegerLiteral number) when byte.TryParse(number.Value,out var parsed)
                    =>parsed.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
                (8,IntegerLiteral{Value:"0"})=>"false",
                (8,IntegerLiteral{Value:"1"})=>"true",
                (11,IntegerLiteral number) when int.TryParse(number.Value,out var parsed)
                    =>parsed.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
                (11,UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative,Expression:IntegerLiteral number})
                    when int.TryParse("-"+number.Value,out var parsed)=>parsed.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
                (9 or 10 or >=12,NullLiteral)=>"null",
                _=>null
            };
            if(defaults[index] is null){return null;}
        }
        return defaults;
    }

    private static bool SalesOrderSignature(IReadOnlyList<NativeParameter> parameters,bool native){
        if(!parameters.Select(static parameter=>parameter.SqlServerName).SequenceEqual(SalesOrderParameters.Select(static parameter=>parameter.Name))
            ||!parameters.Select(static parameter=>parameter.SqlServerType).SequenceEqual(SalesOrderSqlTypes(native))){return false;}
        for(var index=0;index<parameters.Count;index++){
            var parameter=parameters[index];
            if(parameter.IsOutput!=(index==0)){return false;}
            if(!(index switch{
                <7=>parameter.DefaultValue is null,
                7=>parameter.DefaultValue is {Value:int and >=0 and <=255},
                8=>parameter.DefaultValue is {Value:bool},
                11=>parameter.DefaultValue is {Value:int},
                _=>parameter.DefaultValue is {Value:null}
            })){return false;}
        }
        return true;
    }

    private static bool MatchesSalesOrderInsert(StatementList body,bool native){
        if(native){
            if(body.Statements is not [BeginEndAtomicBlockStatement{Options.Count:2} atomic]
                ||!atomic.Options.Any(static option=>option is IdentifierAtomicBlockOption{OptionKind:AtomicBlockOptionKind.IsolationLevel,Value.Value:"SNAPSHOT"})
                ||!atomic.Options.Any(static option=>option is LiteralAtomicBlockOption{OptionKind:AtomicBlockOptionKind.Language,Value:StringLiteral{Value.Length:>0 and <=128}})){
                return false;
            }
            return HasOrderWrites(atomic.StatementList.Statements.ToArray(),"_inmem");
        }
        return body.Statements is [BeginEndBlockStatement{StatementList.Statements:var statements}]
            &&statements.ToArray() is [BeginTransactionStatement,.. var writes,CommitTransactionStatement]
            &&HasOrderWrites(writes,"_ondisk");

        static bool HasOrderWrites(TSqlStatement[] statements,string suffix)=>statements is [
            DeclareVariableStatement{Declarations:[{VariableName.Value:"@OrderDate"}]},
            DeclareVariableStatement{Declarations:[{VariableName.Value:"@SubTotal"}]},
            SelectStatement,
            InsertStatement{InsertSpecification:{Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},var header]},
                InsertSource:ValuesInsertSource}},
            SetVariableStatement{Variable.Name:"@SalesOrderID"},
            InsertStatement{InsertSpecification:{Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},var detail]},
                InsertSource:SelectInsertSource}}
        ]&&header.Value=="SalesOrderHeader"+suffix&&detail.Value=="SalesOrderDetail"+suffix;
    }

    private static bool MatchesWebsiteInvoice(StatementList body)=>
        body.Statements is [BeginEndBlockStatement{StatementList.Statements:[
            PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true},
            DeclareTableVariableStatement{Body.VariableName.Value:"@InvoicesToGenerate"},
            TryCatchStatement{
                TryStatements.Statements:[
                    InsertStatement{InsertSpecification:{
                        Target:VariableTableReference{Variable.Name:"@InvoicesToGenerate"},
                        InsertSource:SelectInsertSource{Select:QuerySpecification{SelectElements:[
                            _,SelectScalarExpression{Expression:NextValueForExpression{SequenceName.Identifiers:[
                                {Value:"Sequences"},{Value:"InvoiceID"}]}},_,_]}}
                    }},
                    IfStatement,BeginTransactionStatement,
                    InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"Invoices"}]}},
                    InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"InvoiceLines"}]}},
                    InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Warehouse"},{Value:"StockItemTransactions"}]}},
                    UpdateStatement{
                        WithCtesAndXmlNamespaces.CommonTableExpressions:[{ExpressionName.Value:"StockItemTotals"}],
                        UpdateSpecification:{
                            Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"sih"}]},
                            FromClause.TableReferences:[QualifiedJoin{
                                FirstTableReference:NamedTableReference{Alias.Value:"sih",SchemaObject.Identifiers:[
                                    {Value:"Warehouse"},{Value:"StockItemHoldings"}]},
                                SecondTableReference:NamedTableReference{SchemaObject.Identifiers:[{Value:"StockItemTotals"}]}
                            }]
                        }
                    },
                    InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"CustomerTransactions"}]}},
                    CommitTransactionStatement
                ],
                CatchStatements.Statements:[IfStatement,PrintStatement,ThrowStatement,ReturnStatement]
            },
            ReturnStatement{Expression:IntegerLiteral{Value:"0"}}
        ]}];

    internal static bool CallsNativeShipInfo(string schema,string name)=>schema=="Sales"&&name=="usp_UpdateSalesOrderShipInfo_inmem";
    internal static bool IsShipInfoWrapper(string schema,string name)=>CallsNativeShipInfo(schema,name)
        ||schema=="Sales"&&name=="usp_UpdateSalesOrderShipInfo_ondisk";
    private static bool IsDemoReset(string schema,string name)=>schema=="Demo"&&name=="usp_DemoReset";
    private static bool IsDemoSeed(string schema,string name)=>schema=="Demo"&&name=="usp_DemoInitSeed";
    private static bool IsTemporalWrite(string schema,string name)=>schema=="HumanResources"&&name=="sp_UpdateEmployee_Temporal"
        ||schema=="Person"&&name is "sp_UpdatePerson_Temporal" or "sp_DeletePerson_Temporal";

    private static bool TemporalWriteSignature(string name,IReadOnlyList<NativeParameter> parameters){
        (string?,string?)[] expected=name switch{
            "sp_UpdateEmployee_Temporal"=>[("@LoginID","nvarchar(256)"),("@JobTitle","nvarchar(50)"),("@MaritalStatus","nchar(1)"),
                ("@Gender","nchar(1)"),("@VacationHours","smallint"),("@SickLeaveHours","smallint")],
            "sp_UpdatePerson_Temporal"=>[("@PersonType","nchar(2)"),("@Title","nvarchar(8)"),("@FirstName","nvarchar(50)"),
                ("@MiddleName","nvarchar(50)"),("@LastName","nvarchar(50)"),("@Suffix","nvarchar(10)"),("@EmailPromotion","smallint")],
            _=>[]
        };
        return parameters is [{SqlServerName:"@BusinessEntityID",SqlServerType:"int",DefaultValue:null},..]
            &&parameters.Skip(1).All(static item=>item.DefaultValue is {Value:null or short or int})
            &&parameters.Skip(1).Select(static item=>(item.SqlServerName,item.SqlServerType)).SequenceEqual(expected);
    }

    internal SqlServerProcedureOptions ProcedureOptions(string schema,string name){
        if(IsDiagramProcedure(schema,name)){return DiagramProcedureOptions(name);}
        if(IsJsonSearch(schema,name)){return SqlServerProcedureOptions.None;}
        if(IsFullTextSearch(schema,name)||IsSimulationPopulation(schema,name)||IsOrderTracking(schema,name)||IsOrderTrackingAppend(schema,name)){
            return SqlServerProcedureOptions.NoCount;
        }
        if(IsVehicleTemperature(schema,name)||IsColdRoomTemperature(schema,name)){return SqlServerProcedureOptions.XactAbort;}
        return this.ExecuteAsOwner
            ?SqlServerProcedureOptions.NoCount|SqlServerProcedureOptions.XactAbort|SqlServerProcedureOptions.ReturnZero
            :SqlServerProcedureOptions.None;
    }

    private bool HasUnsupportedNodes(bool simulation,bool appendTracking,bool vehicle,bool temporal,bool nativeBody,bool callsNativeShip,
        bool demoReset,bool demoSeed,bool tableParameter,bool websiteOrder)=>
        this.Body.Count(static node=>node.Kind==nameof(ExecuteStatement))>(simulation?3:appendTracking||callsNativeShip?1:0)
        ||this.Body.Any(node=>!vehicle&&node.Kind==nameof(OpenJsonTableReference)||!temporal&&node.Kind==nameof(TemporalClause)
            ||!nativeBody&&node.Kind==nameof(BeginEndAtomicBlockStatement)
            ||!demoReset&&node.Kind is (nameof(SetIdentityInsertStatement) or nameof(TruncateTableStatement) or nameof(CheckpointStatement))
            ||!tableParameter&&node.Kind==nameof(VariableTableReference)
            ||node.Kind is (nameof(ExecuteAsStatement) or nameof(RevertStatement) or nameof(CreateTableStatement) or nameof(RaiseErrorStatement))
            ||!websiteOrder&&node.Kind is (nameof(DeclareTableVariableStatement) or nameof(NextValueForExpression))
            ||!demoSeed&&node.Kind is (nameof(DeclareCursorStatement) or nameof(OpenCursorStatement) or nameof(FetchCursorStatement)
                or nameof(CloseCursorStatement) or nameof(DeallocateCursorStatement) or nameof(UpdateStatisticsStatement)));

    internal static string?[]? FullTextDefaults(ProcedureStatementBody procedure){
        if(procedure.Parameters is not [
            {VariableName.Value:"@searchString",Value:null},
            {VariableName.Value:"@useInflectional",Value:IntegerLiteral{Value:var inflectional}},
            {VariableName.Value:"@useThesaurus",Value:IntegerLiteral{Value:var thesaurus}},
            {VariableName.Value:"@language",Value:IntegerLiteral{Value:var language}}]||
            inflectional is not ("0" or "1")||thesaurus is not ("0" or "1")||!int.TryParse(language,out var languageId)){
            return null;
        }
        return [null,inflectional=="1"?"true":"false",thesaurus=="1"?"true":"false",
            languageId.ToString(global::System.Globalization.CultureInfo.InvariantCulture)];
    }

    private static bool MatchesBody(StatementList body,string schema,string name,bool owner){
        if(IsSalesOrderInsert(schema,name)){return MatchesSalesOrderInsert(body,name.EndsWith("_inmem",StringComparison.Ordinal));}
        if(IsWebsiteInvoice(schema,name)){return MatchesWebsiteInvoice(body);}
        if(IsWebsiteOrderInsert(schema,name)){
            return body.Statements is [BeginEndBlockStatement{StatementList.Statements:[
                PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true},
                DeclareTableVariableStatement{Body.VariableName.Value:"@OrdersToGenerate"},
                InsertStatement{InsertSpecification:{
                    Target:VariableTableReference{Variable.Name:"@OrdersToGenerate"},
                    InsertSource:SelectInsertSource{Select:QuerySpecification{
                        FromClause.TableReferences:[VariableTableReference{Variable.Name:"@Orders"}],
                        SelectElements:[_,SelectScalarExpression{Expression:NextValueForExpression{SequenceName.Identifiers:[
                            {Value:"Sequences"},{Value:"OrderID"}]}}]
                    }}
                }},
                TryCatchStatement{
                    TryStatements.Statements:[
                        BeginTransactionStatement,
                        InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"Orders"}]}},
                        InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"OrderLines"}]}},
                        CommitTransactionStatement
                    ],
                    CatchStatements.Statements:[IfStatement,PrintStatement,ThrowStatement,ReturnStatement]
                },
                ReturnStatement{Expression:IntegerLiteral{Value:"0"}}
            ]}];
        }
        if(IsColdRoomTemperature(schema,name)){
            return body.Statements is [BeginEndBlockStatement{StatementList.Statements:[
                PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true},
                TryCatchStatement{
                    TryStatements.Statements:[
                        BeginTransactionStatement,DeclareVariableStatement,DeclareVariableStatement,DeclareVariableStatement,
                        DeclareVariableStatement,DeclareVariableStatement,
                        WhileStatement{Statement:BeginEndBlockStatement{StatementList.Statements:[
                            SelectStatement{QueryExpression:QuerySpecification{FromClause.TableReferences:[
                                VariableTableReference{Variable.Name:"@SensorReadings"}]}},
                            UpdateStatement{UpdateSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[
                                {Value:"Warehouse"},{Value:"ColdRoomTemperatures"}]}},
                            IfStatement{ElseStatement:null,ThenStatement:BeginEndBlockStatement{StatementList.Statements:[
                                InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[
                                    {Value:"Warehouse"},{Value:"ColdRoomTemperatures"}]}}
                            ]}},
                            SetVariableStatement{Variable.Name:"@Counter"}
                        ]}},
                        CommitTransactionStatement
                    ],
                    CatchStatements.Statements:[ThrowStatement,IfStatement,ReturnStatement]
                }
            ]}];
        }
        if(IsEmployeeAsOf(schema,name)){
            return body.Statements is [IfStatement{
                Predicate:BooleanIsNullExpression{IsNot:false,Expression:VariableReference{Name:"@asOf"}},
                ThenStatement:var current,ElseStatement:{} history}]
                &&EmployeeSelect(current) is {TemporalClause:null}
                &&EmployeeSelect(history) is {TemporalClause:{
                    TemporalClauseType:TemporalClauseType.AsOf,StartTime:VariableReference{Name:"@asOf"},EndTime:null}};
        }
        if(IsNativeShipInfo(schema,name)){
            return body.Statements is [BeginEndAtomicBlockStatement{Options.Count:2,StatementList.Statements:[
                DeclareVariableStatement{Declarations.Count:1},
                UpdateStatement{UpdateSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"SalesOrderDetail_inmem"}]}},
                UpdateStatement{UpdateSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"SalesOrderHeader_inmem"}]}}
            ]} atomic]&&atomic.Options.Any(static item=>item is IdentifierAtomicBlockOption{
                OptionKind:AtomicBlockOptionKind.IsolationLevel,Value.Value:"SNAPSHOT"})
                &&atomic.Options.Any(static item=>item is LiteralAtomicBlockOption{
                    OptionKind:AtomicBlockOptionKind.Language,Value:StringLiteral{Value.Length:>0 and <=128}});
        }
        if(IsShipInfoWrapper(schema,name)){
            if(body.Statements is not [BeginEndBlockStatement{StatementList.Statements:var shipStatements}]){return false;}
            if(!CallsNativeShipInfo(schema,name)){
                return shipStatements is [
                    SetVariableStatement{Variable.Name:"@ShipDate"},BeginTransactionStatement,
                    DeclareVariableStatement{Declarations:[{VariableName.Value:"@now"}]},
                    UpdateStatement{UpdateSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"SalesOrderDetail_ondisk"}]}},
                    UpdateStatement{UpdateSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"SalesOrderHeader_ondisk"}]}},
                    CommitTransactionStatement];
            }
            return shipStatements is [
                DeclareVariableStatement{Declarations:[{VariableName.Value:"@retry"}]},
                SetVariableStatement{Variable.Name:"@ShipDate"},
                WhileStatement{Statement:BeginEndBlockStatement{StatementList.Statements:[TryCatchStatement{
                    TryStatements.Statements:[ExecuteStatement call,SetVariableStatement{Variable.Name:"@retry"}],
                    CatchStatements.Statements:[SetVariableStatement{Variable.Name:"@retry"},IfStatement]
                }]}}]
                &&IsCall(call,"Sales","usp_UpdateSalesOrderShipInfo_native",ShipParameters.Select(static parameter=>parameter.Name).ToArray());
        }
        if(IsDemoReset(schema,name)){
            return body.Statements is [BeginEndBlockStatement{StatementList.Statements:var resetStatements}]
                &&resetStatements.ToArray() is [
                TruncateTableStatement{TableName.Identifiers:[{Value:"Sales"},{Value:"SalesOrderDetail_ondisk"}],PartitionRanges.Count:0},
                DeleteStatement inMemoryDetails,DeleteStatement diskHeaders,DeleteStatement inMemoryHeaders,CheckpointStatement{Duration:null},
                .. var reload,CheckpointStatement{Duration:null}
            ]
                &&Deletes(inMemoryDetails,"SalesOrderDetail_inmem")&&Deletes(diskHeaders,"SalesOrderHeader_ondisk")
                &&Deletes(inMemoryHeaders,"SalesOrderHeader_inmem")&&reload.Length==12
                &&Reload(reload.Take(3).ToArray(),"SalesOrderHeader_inmem","SalesOrderHeader")
                &&Reload(reload.Skip(3).Take(3).ToArray(),"SalesOrderHeader_ondisk","SalesOrderHeader_inmem")
                &&Reload(reload.Skip(6).Take(3).ToArray(),"SalesOrderDetail_inmem","SalesOrderDetail")
                &&Reload(reload.Skip(9).ToArray(),"SalesOrderDetail_ondisk","SalesOrderDetail_inmem");

            static bool Deletes(DeleteStatement statement,string table)=>statement.DeleteSpecification is{
                Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},var name]},WhereClause:null,FromClause:null,TopRowFilter:null
            }&&name.Value==table;
            static bool Reload(TSqlStatement[] statements,string target,string source)=>statements is [
                SetIdentityInsertStatement{IsOn:true,Table.Identifiers:[{Value:"Sales"},var onTarget]},
                InsertStatement{InsertSpecification:{
                    Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},var insertTarget]},
                    InsertSource:SelectInsertSource{Select:QuerySpecification{FromClause.TableReferences:[
                        NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},var sourceName]}
                    ]}}
                }},
                SetIdentityInsertStatement{IsOn:false,Table.Identifiers:[{Value:"Sales"},var offTarget]}
            ]&&onTarget.Value==target&&insertTarget.Value==target&&offTarget.Value==target&&sourceName.Value==source;
        }
        if(IsDemoSeed(schema,name)){
            return body.Statements is [BeginEndBlockStatement{StatementList.Statements:[
                DeclareVariableStatement,DeclareVariableStatement,
                DeclareCursorStatement{Name.Value:"seed_cursor",CursorDefinition.Select.QueryExpression:QuerySpecification{
                    FromClause.TableReferences:[NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"SpecialOfferProduct_inmem"}]}]}},
                OpenCursorStatement{Cursor.Name.Value:"seed_cursor"},
                FetchCursorStatement{Cursor.Name.Value:"seed_cursor"},BeginTransactionStatement,
                DeleteStatement{DeleteSpecification:{
                    Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Demo"},{Value:"DemoSalesOrderHeaderSeed"}]},WhereClause:null}},
                InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Demo"},{Value:"DemoSalesOrderHeaderSeed"}]}},
                WhileStatement{Statement:BeginEndBlockStatement{StatementList.Statements:[
                    InsertStatement{InsertSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Demo"},{Value:"DemoSalesOrderDetailSeed"}]}},
                    SetVariableStatement{Variable.Name:"@i"},FetchCursorStatement{Cursor.Name.Value:"seed_cursor"}]}},
                CloseCursorStatement{Cursor.Name.Value:"seed_cursor"},
                DeallocateCursorStatement{Cursor.Name.Value:"seed_cursor"},CommitTransactionStatement,
                UpdateStatisticsStatement{SchemaObjectName.Identifiers:[{Value:"Demo"},{Value:"DemoSalesOrderDetailSeed"}]}
            ]}];
        }
        if(IsTemporalWrite(schema,name)){
            if(name=="sp_DeletePerson_Temporal"){
                return body.Statements is [
                    DeleteStatement{DeleteSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"HumanResources"},{Value:"Employee_Temporal"}]}},
                    DeleteStatement{DeleteSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Person"},{Value:"Person_Temporal"}]}}];
            }
            var table=name=="sp_UpdatePerson_Temporal"?"Person_Temporal":"Employee_Temporal";
            return body.Statements is [IfStatement{ElseStatement:null,ThenStatement:UpdateStatement{
                UpdateSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[var ownerSchema,var tableName]}}}]
                &&ownerSchema.Value==schema&&tableName.Value==table;
        }
        if(body.Statements is not [BeginEndBlockStatement{StatementList.Statements:var statements}]){return false;}
        if(IsFullTextSearch(schema,name)){
            return statements is [PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},
                DeclareVariableStatement,IfStatement{ElseStatement:null},IfStatement{ElseStatement:not null}];
        }
        if(IsJsonSearch(schema,name)){
            return statements is [SelectStatement{Into:null,On:null,WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,
                QueryExpression:QuerySpecification{ForClause:JsonForClause,FromClause.TableReferences.Count:1}}];
        }
        if(IsSimulationPopulation(schema,name)){
            return statements is [PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},var setup,
                DeclareVariableStatement{Declarations.Count:1},DeclareVariableStatement{Declarations.Count:1},
                DeclareVariableStatement{Declarations.Count:1},var daily,var cleanup]
                &&IsCall(setup,"DataLoadSimulation","Configuration_ApplyDataLoadSimulationProcedures",[])
                &&IsCall(daily,"DataLoadSimulation","DailyProcessToCreateHistory",["@StartDate","@EndDate","@AverageNumberOfCustomerOrdersPerDay",
                    "@SaturdayPercentageOfNormalWorkDay","@SundayPercentageOfNormalWorkDay","@UpdateCustomFields","@IsSilentMode","@AreDatesPrinted"])
                &&IsCall(cleanup,"DataLoadSimulation","Configuration_RemoveDataLoadSimulationProcedures",[]);
        }
        if(IsOrderTracking(schema,name)){
            if(statements is not [PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},..,SelectStatement]){
                return false;
            }
            return statements.Count==2||statements is [_,IfStatement{ElseStatement:null,
                Predicate:BooleanParenthesisExpression{Expression:BooleanIsNullExpression{IsNot:false,Expression:VariableReference}},
                ThenStatement:BeginEndBlockStatement{StatementList.Statements:[ReturnStatement{Expression:null}]}},_];
        }
        if(IsOrderTrackingAppend(schema,name)){
            return statements is [PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},TryCatchStatement{
                TryStatements.Statements:[BeginTransactionStatement,DeclareVariableStatement{Declarations.Count:1},
                    SetVariableStatement,IfStatement{ElseStatement:null},InsertStatement{InsertSpecification:{
                        Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Sales"},{Value:"OrderTracking"}]},
                        InsertSource:ValuesInsertSource}},CommitTransactionStatement],
                CatchStatements.Statements:[IfStatement{ElseStatement:null,ThenStatement:BeginEndBlockStatement{
                    StatementList.Statements:[RollbackTransactionStatement]}},var log]}]
                &&IsCall(log,"dbo","uspLogError",[]);
        }
        if(IsVehicleTemperature(schema,name)){
            return statements is [PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true},DeclareVariableStatement,DeclareVariableStatement,
                IfStatement{ElseStatement:null},TryCatchStatement{TryStatements.Statements:[BeginTransactionStatement,
                    InsertStatement{InsertSpecification:{
                        Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Warehouse"},{Value:"VehicleTemperatures"}]},
                        InsertSource:SelectInsertSource{Select:QuerySpecification{
                            FromClause.TableReferences:[OpenJsonTableReference]}}}},IfStatement{ElseStatement:null},CommitTransactionStatement]}];
        }
        if(owner){
            return statements is [
                PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},
                PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true},
                UpdateStatement{UpdateSpecification.Target:NamedTableReference{SchemaObject.Identifiers:[{Value:"Application"},{Value:"People"}]}},
                IfStatement{ElseStatement:null,ThenStatement:BeginEndBlockStatement{StatementList.Statements:var failure}}
            ]&&failure.Count>=3&&failure[^2] is ThrowStatement&&failure[^1] is ReturnStatement&&
                failure.Take(failure.Count-2).All(static statement=>statement is PrintStatement);
        }
        return statements is [PredicateSetStatement{Options:SetOptions.AnsiWarnings,IsOn:false},..];
    }

    private static NamedTableReference? EmployeeSelect(TSqlStatement statement)=>
        statement is SelectStatement{Into:null,On:null,WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,
            QueryExpression:QuerySpecification{SelectElements:[SelectStarExpression{Qualifier:null}],TopRowFilter:null,
                WhereClause:null,GroupByClause:null,HavingClause:null,OrderByClause:null,ForClause:null,
                FromClause.TableReferences:[NamedTableReference{SchemaObject.Identifiers:[
                    {Value:"HumanResources"},{Value:"vEmployeePersonTemporalInfo"}]} view]}}?view:null;

    private static bool IsCall(TSqlStatement statement,string schema,string name,string[] parameters)=>
        statement is ExecuteStatement{Options.Count:0,ExecuteSpecification:{Variable:null,ExecuteContext:null,LinkedServer:null,
            ExecutableEntity:ExecutableProcedureReference{AdHocDataSource:null,Parameters:var arguments,ProcedureReference:{
                ProcedureVariable:null,ProcedureReference:{Number:null,Name.Identifiers:[var owner,var member]}}}}}
        &&owner.Value==schema&&member.Value==name&&arguments.All(static argument=>!argument.IsOutput&&argument.ParameterValue is VariableReference or IntegerLiteral)
        &&arguments.Select(static argument=>argument.Variable?.Name).SequenceEqual(parameters);

    internal IReadOnlyList<(string Schema,string Table)> ReferencedTables(string schema,string name){
        var visitor=new TableReferences(IsWebsiteInvoice(schema,name),IsDiagramProcedure(schema,name)?name:null);
        this.Restore().Accept(visitor);
        return visitor.Tables.ToArray();
    }

    private sealed class TableReferences(bool websiteInvoice,string? diagram):TSqlFragmentVisitor{
        internal HashSet<(string Schema,string Table)> Tables{get;}=[];

        public override void ExplicitVisit(NamedTableReference node){
            if(websiteInvoice&&node.SchemaObject.Identifiers is [{Value:"sih" or "StockItemTotals"}]){return;}
            if(diagram=="sp_helpdiagrams"&&node.SchemaObject.Identifiers is [{Value:"sysdiagrams"}]){
                this.Tables.Add(("dbo","sysdiagrams"));
                return;
            }
            if(diagram=="sp_upgraddiagrams"&&node.SchemaObject.Identifiers is [{Value:"dbo"},{Value:"dtproperties"}]){return;}
            if(node.SchemaObject.Identifiers is not [var schema,var table]){
                throw Invalid("表の参照先をスキーマ付きで解決できません。");
            }
            this.Tables.Add((schema.Value,table.Value));
        }

        public override void ExplicitVisit(FullTextTableReference node){
            if(node.TableName.Identifiers is not [var schema,var table]){
                throw Invalid("全文検索の対象表をスキーマ付きで解決できません。");
            }
            this.Tables.Add((schema.Value,table.Value));
        }
    }

    private static ProcedureStatementBody Parse(string sql){
        using var text=new StringReader(sql);
        var parsed=new TSql180Parser(true).Parse(text,out var errors);
        if(errors.Count!=0||parsed is not TSqlScript{Batches:[{Statements:[ProcedureStatementBody procedure]}]}){
            throw Invalid("再構成した SQL が単一の手続き定義ではありません。");
        }
        return procedure;
    }

    private string WithSourceLines(IList<TSqlParserToken> tokens,IReadOnlyList<int> offsets){
        if(this.SourceLines is not{} lines||lines.Length!=offsets.Count||lines.Any(static line=>line is <0 or >10000)){
            throw Invalid("手続きの行番号が不正です。");
        }
        var anchors=new Dictionary<int,int>();
        for(var index=0;index<offsets.Count;index++){
            if(lines[index]==0){continue;}
            if(!anchors.TryAdd(offsets[index],lines[index])&&anchors[offsets[index]]!=lines[index]){
                throw Invalid("構文ノードの行番号が一致しません。");
            }
        }
        var builder=new StringBuilder();
        var currentLine=1;
        var previousEnd=0;
        foreach(var token in tokens){
            if(token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.EndOfFile){continue;}
            if(anchors.TryGetValue(token.Offset,out var nextLine)&&nextLine!=currentLine){
                if(nextLine<currentLine){throw Invalid("構文ノードの行番号が逆順です。");}
                builder.Append('\n',nextLine-currentLine);
                currentLine=nextLine;
            }else if(token.Offset>previousEnd){builder.Append(' ');}
            builder.Append(token.Text);
            currentLine+=token.Text.Count(static character=>character=='\n');
            previousEnd=token.Offset+token.Text.Length;
        }
        return builder.ToString();
    }

    private StatementList Restore()=>this.RestoreFragment<StatementList>(configuration:false);

    internal T RestoreFragment<T>(bool configuration=true) where T:TSqlFragment{
        if(this.Body is not{Length:>0 and <=10000}){throw Invalid("手続きの本体がありません。");}
        var visited=new bool[this.Body.Length];
        var body=(T)this.Read(0,typeof(T),0,visited,configuration);
        if(visited.Contains(false)){throw Invalid("未接続の構文ノードです。");}
        return body;
    }

    private static SqlServerTransactionalProcedure Capture(ProcedureStatementBody procedure,out List<int> offsets)=>
        CaptureFragment(procedure.StatementList,procedure.StartLine,false,out offsets);

    internal static SqlServerTransactionalProcedure CaptureFragment(TSqlFragment root)=>CaptureFragment(root,root.StartLine,true,out _);

    private static SqlServerTransactionalProcedure CaptureFragment(TSqlFragment root,int startLine,bool configuration,out List<int> offsets){
        var nodes=new List<Node>();
        var lines=new List<int>();
        var positions=new List<int>();
        _=CaptureNode(root,0);
        offsets=positions;
        return new(nodes.ToArray(),lines.ToArray(),LeadingLines:startLine-1);

        int CaptureNode(TSqlFragment fragment,int depth){
            var type=fragment.GetType();
            if(depth>64||nodes.Count>=10000||!Members.TryGetValue(type,out var properties)
                ||!configuration&&!Nodes.ContainsKey(type.Name)){throw Invalid(type.Name);}
            var index=nodes.Count;
            var fields=new SortedDictionary<string,JsonElement>(StringComparer.Ordinal);
            nodes.Add(new(type.Name,fields));
            lines.Add(fragment.StartOffset<0||fragment.StartLine<=0?0:fragment.StartLine-startLine+1);
            positions.Add(fragment.StartOffset);
            foreach(var (name,property) in properties){
                var value=fragment is MaxLiteral&&name==nameof(MaxLiteral.Value)?"MAX":property.GetValue(fragment);
                if(value is null){continue;}
                if(value is TSqlFragment child){
                    fields.Add(name,JsonSerializer.SerializeToElement(CaptureNode(child,depth+1)));
                }else if(ItemType(property.PropertyType) is not null&&value is IList children){
                    if(children.Count==0){continue;}
                    fields.Add(name,JsonSerializer.SerializeToElement(children.Cast<TSqlFragment>().Select(child=>CaptureNode(child,depth+1)).ToArray()));
                }else if(Scalar(property.PropertyType)){
                    fields.Add(name,JsonSerializer.SerializeToElement(value,property.PropertyType));
                }else{throw Invalid(type.Name+"."+name);}
            }
            return index;
        }
    }

    private TSqlFragment Read(int index,Type expected,int depth,bool[] visited,bool configuration){
        if(depth>64||index<0||index>=this.Body.Length||visited[index]||this.Body[index] is not{Kind:{} kind,Members:{} fields}||
            !Nodes.TryGetValue(kind,out var type)&&(!configuration||!ConfigurationNodes.TryGetValue(kind,out type))||
            !expected.IsAssignableFrom(type)||Activator.CreateInstance(type) is not TSqlFragment fragment){
            throw Invalid("不正な構文ノードです。");
        }
        visited[index]=true;
        foreach(var (name,value) in fields){
            if(!Members[type].TryGetValue(name,out var property)){throw Invalid(kind+"."+name);}
            var target=property.PropertyType;
            if(ItemType(target) is{} itemType&&property.GetValue(fragment) is IList items&&value.ValueKind==JsonValueKind.Array){
                foreach(var item in value.EnumerateArray()){items.Add(Child(item,itemType));}
            }else if(typeof(TSqlFragment).IsAssignableFrom(target)){
                property.SetValue(fragment,Child(value,target));
            }else if(Scalar(target)){
                property.SetValue(fragment,value.Deserialize(target));
            }else{throw Invalid(kind+"."+name);}
        }
        return fragment;

        TSqlFragment Child(JsonElement reference,Type target){
            if(reference.ValueKind!=JsonValueKind.Number||!reference.TryGetInt32(out var next)||next<=index){
                throw Invalid("不正な構文ノード参照です。");
            }
            return this.Read(next,target,depth+1,visited,configuration);
        }
    }

    private static Type? ItemType(Type type)=>type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(IList<>)&&
        typeof(TSqlFragment).IsAssignableFrom(type.GetGenericArguments()[0])?type.GetGenericArguments()[0]:null;

    private static bool Scalar(Type type){
        var valueType=Nullable.GetUnderlyingType(type)??type;
        return valueType==typeof(string)||valueType==typeof(bool)||valueType==typeof(int)||valueType.IsEnum;
    }

    private static NotSupportedException Invalid(string detail)=>new("SQL Server の手続き構文を復元できません。 "+detail);
}
