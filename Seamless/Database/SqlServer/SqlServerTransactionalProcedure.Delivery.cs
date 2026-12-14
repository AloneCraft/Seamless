using Microsoft.SqlServer.TransactSql.ScriptDom;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.Rdbms;
using System.Globalization;

namespace Seamless.Database.SqlServer;

internal sealed partial record SqlServerTransactionalProcedure{
    internal sealed record DeliverySettings(int First,int Last,int Step,bool Descending,string DistrictText,string OrderText,string TimeText){
        internal static readonly DeliverySettings Default=new(1,10,1,false,"D: ","O: ","time ");
        internal bool IsSupported=>this.First is >=0 and <=255&&this.Last is >=0 and <=255&&this.Step is >=1 and <=255&&
            SupportedText(this.DistrictText)&&SupportedText(this.OrderText)&&SupportedText(this.TimeText);

        private static bool SupportedText(string value)=>value.Length<=256&&!value.Any(char.IsControl);
    }

    internal static DeliverySettings? ReadDelivery(RoutineCatalog routine){
        if(routine is not{SchemaName:"dbo",Name:"delivery",HasMutation:true,Definition:{} definition}){return null;}
        try{
            var source=Parse(definition);
            if(source.StatementList.Statements is not [BeginEndBlockStatement{StatementList.Statements:[_,_,_,TryCatchStatement{
                TryStatements.Statements:[_,SetVariableStatement{Expression:IntegerLiteral first},WhileStatement{
                    Predicate:BooleanComparisonExpression{SecondExpression:IntegerLiteral last},
                    Statement:BeginEndBlockStatement{StatementList.Statements:[_,SelectStatement{
                        QueryExpression:QuerySpecification{OrderByClause.OrderByElements:[var order]}},_,_,PrintStatement print,
                        SetVariableStatement{Expression:BinaryExpression{SecondExpression:IntegerLiteral step}}]}
                },_]},_]}]){return null;}
            var operands=SqlPrintOperands(print.Expression).ToArray();
            if(operands is not [StringLiteral district,_,StringLiteral orderText,_,StringLiteral time,_]||
                !int.TryParse(first.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var start)||
                !int.TryParse(last.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var end)||
                !int.TryParse(step.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var increment)){return null;}
            var settings=new DeliverySettings(start,end,increment,order.SortOrder==SortOrder.Descending,district.Value,orderText.Value,time.Value);
            return settings.IsSupported&&SqlServerTemporalChangeProgram.SameDefinition(source,Parse(DeliverySql(settings)),null)?settings:null;
        }catch(NotSupportedException){return null;}
    }

    private static IEnumerable<ScalarExpression> SqlPrintOperands(ScalarExpression expression){
        while(expression is BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add} add){
            foreach(var item in SqlPrintOperands(add.FirstExpression)){yield return item;}
            expression=add.SecondExpression;
        }
        yield return expression;
    }

    internal static DeliverySettings? ReadDelivery(BlockSyntax body,string container,string databaseNamespace){
        if(body.Statements.OfType<TryStatementSyntax>().ToArray() is not [{Block.Statements:[ForStatementSyntax loop,_]}]||
            loop.Declaration is not {Variables:[{Initializer.Value:LiteralExpressionSyntax first}]}||
            loop.Condition is not BinaryExpressionSyntax{Right:LiteralExpressionSyntax last}||
            first.Token.Value is not int start||last.Token.Value is not int end||loop.Statement is not BlockSyntax block||
            block.Statements is not [_,LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:InvocationExpressionSyntax{
                Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:var aggregate}}}]},..,ExpressionStatementSyntax{
                Expression:InvocationExpressionSyntax{ArgumentList.Arguments:[{Expression:var message}]}}]||
            aggregate is not ("Min" or "Max")){return null;}
        int step;
        var postfix=loop.Incrementors is [PostfixUnaryExpressionSyntax];
        if(postfix){step=1;}
        else if(loop.Incrementors is [AssignmentExpressionSyntax{Right:LiteralExpressionSyntax{Token.Value:int increment}}]){step=increment;}
        else{return null;}
        var parts=CSharpPrintOperands(message).ToArray();
        if(parts is not [LiteralExpressionSyntax{Token.Value:string district},_,LiteralExpressionSyntax{Token.Value:string orderText},_,
            LiteralExpressionSyntax{Token.Value:string time},_]){return null;}
        var settings=new DeliverySettings(start,end,step,aggregate=="Max",district,orderText,time);
        var expected=SyntaxFactory.ParseStatement(DeliveryBody(container,databaseNamespace,settings,postfix));
        return settings.IsSupported&&SyntaxFactory.AreEquivalent(expected,body)?settings:null;
    }

    private static IEnumerable<ExpressionSyntax> CSharpPrintOperands(ExpressionSyntax expression){
        while(expression is BinaryExpressionSyntax add&&add.IsKind(SyntaxKind.AddExpression)){
            foreach(var item in CSharpPrintOperands(add.Left)){yield return item;}
            expression=add.Right;
        }
        yield return expression;
    }

    internal static SqlServerTransactionalProcedure Delivery(DeliverySettings? settings=null)=>Capture(Parse(DeliverySql(settings??DeliverySettings.Default)),out _);

    internal static string DeliveryBody(string container,string databaseNamespace,DeliverySettings settings,bool postfix=true)=>$$"""
        {
            int? orderId=null;
            int? customerId=null;
            int? total=null;
            var statementLine=0;
            var rows=(global::{{container}}.Readers.dbo.IReader)q;
            using var tryScope=sqlOutput.EnterTry();
            try{
                for(var district={{settings.First}};district<={{settings.Last}};district{{(postfix&&settings.Step==1?"++":"+="+settings.Step.ToString(CultureInfo.InvariantCulture))}}){
                    statementLine=21;
                    var next=global::System.Linq.Enumerable.{{(settings.Descending?"Max":"Min")}}(global::System.Linq.Enumerable.Where(rows.new_order,row=>row.no_w_id==d_w_id&&row.no_d_id==district),row=>(int?)row.no_o_id);
                    if(next is int selected){
                        orderId=selected;
                        statementLine=30;
                        sqlOutput.DeleteWhere("dbo","new_order",(global::{{databaseNamespace}}.Tables.dbo.new_order row)=>row.no_w_id==d_w_id&&row.no_d_id==district&&row.no_o_id==selected);
                        statementLine=34;
                        sqlOutput.UpdateWhere("dbo","orders",nameof(global::{{databaseNamespace}}.Tables.dbo.orders.o_carrier_id),
                            (global::{{databaseNamespace}}.Tables.dbo.orders row)=>row.o_w_id==d_w_id&&row.o_d_id==district&&row.o_id==selected,row=>{
                                customerId=row.o_c_id;
                                return sqlOutput.AssignWithAnsiWarningsOff<byte>(()=>checked((byte?)d_o_carrier_id),220,2,statementLine);
                            });
                        total=0;
                        statementLine=41;
                        sqlOutput.UpdateWhere("dbo","order_line",nameof(global::{{databaseNamespace}}.Tables.dbo.order_line.ol_delivery_d),
                            (global::{{databaseNamespace}}.Tables.dbo.order_line row)=>row.ol_w_id==d_w_id&&row.ol_d_id==district&&row.ol_o_id==selected,row=>{
                                var date=sqlOutput.AssignWithAnsiWarningsOff<global::System.DateTime>(()=>global::Seamless.Database.SqlServer.Functions.SqlTemporal.ToDateTime(timestamp),242,3,statementLine);
                                total=sqlOutput.AssignWithAnsiWarningsOff<int>(()=>(int?)global::Seamless.Database.SqlServer.Functions.ConversionFunctions.MoneyToInteger(total+row.ol_amount,int.MinValue,int.MaxValue,"int",true),8115,2,statementLine);
                                return date;
                            });
                    }
                    statementLine=48;
                    sqlOutput.UpdateWhere("dbo","customer",nameof(global::{{databaseNamespace}}.Tables.dbo.customer.c_balance),
                        (global::{{databaseNamespace}}.Tables.dbo.customer row)=>row.c_w_id==d_w_id&&row.c_d_id==district&&row.c_id==customerId,
                        row=>sqlOutput.AssignWithAnsiWarningsOff<decimal>(()=>global::Seamless.Database.SqlServer.Functions.ConversionFunctions.ToMoney(row.c_balance+total,false),8115,2,statementLine));
                    var text=global::Seamless.Database.SqlServer.Functions.ConversionFunctions.DateTimeToString(timestamp,global::Seamless.Database.SqlServer.Functions.SqlTemporalType.DateTime2,scale:0);
                    var districtText=global::Seamless.Database.SqlServer.Functions.ConversionFunctions.IntegerToString(district);
                    var orderText=global::Seamless.Database.SqlServer.Functions.ConversionFunctions.IntegerToString(orderId);
                    sqlOutput.Print({{SymbolDisplay.FormatLiteral(settings.DistrictText,true)}}+districtText+{{SymbolDisplay.FormatLiteral(settings.OrderText,true)}}+orderText+{{SymbolDisplay.FormatLiteral(settings.TimeText,true)}}+text);
                }
                sqlOutput.Write(new global::Seamless.Database.ResultSet([
                    global::Seamless.Database.ResultColumn.FromSql<int>("@d_w_id",true,"int",null,null,null,null),
                    global::Seamless.Database.ResultColumn.FromSql<int>("@d_o_carrier_id",true,"int",null,null,null,null),
                    global::Seamless.Database.ResultColumn.FromSql<global::System.DateTime>("@TIMESTAMP",true,"datetime2",null,null,0,null)
                ],[[d_w_id,d_o_carrier_id,timestamp]]));
            }catch(global::Seamless.Database.Query.SqlQueryException error){
                using var catchScope=sqlOutput.EnterCatch(error,statementLine);
                var info=sqlOutput.Error!;
                sqlOutput.Write(new global::Seamless.Database.ResultSet([
                    global::Seamless.Database.ResultColumn.FromSql<int>("ErrorNumber",true,"int",null,null,null,null),
                    global::Seamless.Database.ResultColumn.FromSql<int>("ErrorSeverity",true,"int",null,null,null,null),
                    global::Seamless.Database.ResultColumn.FromSql<int>("ErrorState",true,"int",null,null,null,null),
                    global::Seamless.Database.ResultColumn.FromSql<string>("ErrorProcedure",true,"nvarchar",128,null,null,null),
                    global::Seamless.Database.ResultColumn.FromSql<int>("ErrorLine",true,"int",null,null,null,null),
                    global::Seamless.Database.ResultColumn.FromSql<string>("ErrorMessage",true,"nvarchar",4000,null,null,null)
                ],[[info.Number,info.Severity,info.State,info.Procedure,info.Line,info.Message]]));
                sqlOutput.RollbackTransaction();
            }
            return 0;
        }
        """;

    private static string DeliverySql(DeliverySettings settings)=>$$"""
        CREATE PROCEDURE [dbo].[delivery]
                    @d_w_id int,
                    @d_o_carrier_id int,
                    @timestamp datetime2(0)
                    AS
                    BEGIN
                    SET ANSI_WARNINGS OFF
                    DECLARE
                    @d_no_o_id int,
                    @d_d_id int,
                    @d_c_id int,
                    @d_ol_total int
                    BEGIN TRANSACTION
                    BEGIN TRY
                    DECLARE
                    @loop_counter int
                    SET @loop_counter = {{settings.First}}
                    WHILE @loop_counter <= {{settings.Last}}
                    BEGIN
                    SET @d_d_id = @loop_counter
                    SELECT TOP 1
                    @d_no_o_id = no_o_id
                    FROM dbo.new_order WITH (serializable updlock)
                    WHERE no_w_id = @d_w_id AND
                    no_d_id = @d_d_id
                    ORDER BY no_o_id {{(settings.Descending?"DESC":"ASC")}}
                    IF (@@rowcount <> 0)
                    BEGIN
                    -- claim the order for this district
                    DELETE dbo.new_order
                    WHERE no_w_id = @d_w_id AND
                    no_d_id = @d_d_id AND
                    no_o_id = @d_no_o_id
                    UPDATE dbo.orders
                    SET o_carrier_id = @d_o_carrier_id
                    , @d_c_id = orders.o_c_id
                    WHERE orders.o_id = @d_no_o_id
                    AND orders.o_d_id = @d_d_id
                    AND orders.o_w_id = @d_w_id
                    SET @d_ol_total = 0
                    UPDATE dbo.order_line
                    SET ol_delivery_d = @timestamp
                    , @d_ol_total = @d_ol_total + ol_amount
                    WHERE order_line.ol_o_id = @d_no_o_id
                    AND order_line.ol_d_id = @d_d_id
                    AND order_line.ol_w_id = @d_w_id
                    END
                    UPDATE dbo.customer SET c_balance = customer.c_balance + @d_ol_total
                    WHERE customer.c_id = @d_c_id
                    AND customer.c_d_id = @d_d_id
                    AND customer.c_w_id = @d_w_id

                    PRINT
                    {{SqlText(settings.DistrictText)}}
                    +
                    ISNULL(CAST(@d_d_id AS nvarchar(4000)), '')
                    +
                    {{SqlText(settings.OrderText)}}
                    +
                    ISNULL(CAST(@d_no_o_id AS nvarchar(4000)), '')
                    +
                    {{SqlText(settings.TimeText)}}
                    +
                    ISNULL(CAST(@timestamp AS nvarchar(4000)), '')
                    SET @loop_counter = @loop_counter + {{settings.Step}}
                    END
                    SELECT @d_w_id as N'@d_w_id', @d_o_carrier_id as N'@d_o_carrier_id', @timestamp as N'@TIMESTAMP'
                    END TRY
                    BEGIN CATCH
                    SELECT
                    ERROR_NUMBER() AS ErrorNumber
                    ,ERROR_SEVERITY() AS ErrorSeverity
                    ,ERROR_STATE() AS ErrorState
                    ,ERROR_PROCEDURE() AS ErrorProcedure
                    ,ERROR_LINE() AS ErrorLine
                    ,ERROR_MESSAGE() AS ErrorMessage;
                    IF @@TRANCOUNT > 0
                    ROLLBACK TRANSACTION;
                    END CATCH;
                    IF @@TRANCOUNT > 0
                    COMMIT TRANSACTION;
                END
        """;

    private static string SqlText(string value)=>(value.Any(static character=>character>127)?"N'":"'")+
        value.Replace("'","''",StringComparison.Ordinal)+"'";
}
