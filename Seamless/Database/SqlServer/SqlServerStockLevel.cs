using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerStockLevel(int HistoryLength){
    internal static SqlServerStockLevel? Read(RoutineCatalog routine,ProcedureStatementBody procedure,Action<string>? report=null){
        if(routine is not{SchemaName:"dbo",Name:"slev",Parameters.Count:3}){return null;}
        var history=new History();
        procedure.Accept(history);
        if(history.Length is not >0){return null;}
        var program=new SqlServerStockLevel(history.Length.Value);
        using var reader=new StringReader(program.ToSql(routine.SchemaName,routine.Name));
        var parsed=new TSql170Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[{Statements:[ProcedureStatementBody restored]}]}
            &&SqlServerTemporalChangeProgram.SameDefinition(procedure,restored,report)?program:null;
    }

    internal string ToSql(string schema,string name){
        if(schema!="dbo"||name!="slev"||this.HistoryLength<=0){throw new NotSupportedException("TPC_C の在庫照会定義が不正です。");}
        return $"""
            CREATE PROCEDURE [dbo].[slev] @st_w_id int, @st_d_id int, @threshold int AS
            BEGIN
                DECLARE @st_o_id_low int, @st_o_id_high int;
                BEGIN TRANSACTION;
                BEGIN TRY
                    SELECT @st_o_id_low = district.d_next_o_id - {this.HistoryLength.ToString(CultureInfo.InvariantCulture)},
                           @st_o_id_high = district.d_next_o_id - 1
                    FROM dbo.district
                    WHERE district.d_w_id = @st_w_id AND district.d_id = @st_d_id;
                    SELECT COUNT(DISTINCT stock.s_i_id)
                    FROM dbo.order_line, dbo.stock
                    WHERE order_line.ol_w_id = @st_w_id AND order_line.ol_d_id = @st_d_id
                        AND order_line.ol_o_id BETWEEN @st_o_id_low AND @st_o_id_high
                        AND stock.s_w_id = order_line.ol_w_id AND stock.s_i_id = order_line.ol_i_id
                        AND stock.s_quantity < @threshold
                    OPTION (ORDER GROUP, LOOP JOIN, MAXDOP 1);
                END TRY
                BEGIN CATCH
                    SELECT ERROR_NUMBER() AS ErrorNumber, ERROR_SEVERITY() AS ErrorSeverity, ERROR_STATE() AS ErrorState,
                           ERROR_PROCEDURE() AS ErrorProcedure, ERROR_LINE() AS ErrorLine, ERROR_MESSAGE() AS ErrorMessage;
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                END CATCH;
                IF @@TRANCOUNT > 0 COMMIT TRANSACTION;
            END;
            """;
    }

    private sealed class History:TSqlFragmentVisitor{
        internal int? Length{get;private set;}

        public override void ExplicitVisit(SelectSetVariable node){
            if(node is {Variable.Name:"@st_o_id_low",Expression:BinaryExpression{
                BinaryExpressionType:BinaryExpressionType.Subtract,SecondExpression:IntegerLiteral literal}}
                &&int.TryParse(literal.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var length)){
                this.Length=length;
            }
        }
    }
}
