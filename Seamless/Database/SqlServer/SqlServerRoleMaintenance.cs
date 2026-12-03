using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal enum SqlServerRoleMaintenance{
    CreateRoleIfMissing,
    AddMemberIfMissing,
}

internal static class SqlServerRoleMaintenanceDefinition{
    internal static SqlServerRoleMaintenance? Read(RoutineCatalog routine,ProcedureStatementBody procedure){
        if(routine.SchemaName!="Application"||procedure.Parameters.Any(static parameter=>parameter.Value is not null)||
            procedure.Options is not [ExecuteAsProcedureOption{ExecuteAs.ExecuteAsOption:ExecuteAsOption.Owner}]||
            procedure.Parameters.Any(static parameter=>parameter.DataType is not UserDataTypeReference{Name.Identifiers:[var type]}
                ||!type.Value.Equals("sysname",StringComparison.OrdinalIgnoreCase))){
            return null;
        }
        if(procedure.Parameters.Select(static parameter=>parameter.VariableName.Value).ToArray() is not [var role,..var member]||
            role!="@RoleName"||member is not ([] or ["@UserName"])){
            return null;
        }
        var operation=member.Length==0?SqlServerRoleMaintenance.CreateRoleIfMissing:SqlServerRoleMaintenance.AddMemberIfMissing;
        using var rebuilt=new StringReader(operation.ToSql(routine.SchemaName,routine.Name));
        var parsed=new TSql180Parser(true).Parse(rebuilt,out var errors);
        return errors.Count==0&&parsed is TSqlScript{Batches:[{Statements:[ProcedureStatementBody expected]}]}&&
            SqlServerTemporalChangeProgram.SameDefinition(procedure.StatementList,expected.StatementList,null)?operation:null;
    }

    internal static string ToSql(this SqlServerRoleMaintenance operation,string schema,string name){
        var parameters=operation==SqlServerRoleMaintenance.CreateRoleIfMissing
            ?"@RoleName sysname":"@RoleName sysname, @UserName sysname";
        return $"CREATE PROCEDURE {SqlServerSchemaScript.Quote(schema)}.{SqlServerSchemaScript.Quote(name)} {parameters} WITH EXECUTE AS OWNER AS\n"+Body(operation);
    }

    private static string Body(SqlServerRoleMaintenance operation){
        var check=operation switch{
            SqlServerRoleMaintenance.CreateRoleIfMissing=>"SELECT 1 FROM sys.database_principals WHERE name = @RoleName AND type = N'R'",
            SqlServerRoleMaintenance.AddMemberIfMissing=>"""
                SELECT 1 FROM sys.database_role_members AS drm
                INNER JOIN sys.database_principals AS dpr
                ON drm.role_principal_id = dpr.principal_id AND dpr.type = N'R'
                INNER JOIN sys.database_principals AS dpu
                ON drm.member_principal_id = dpu.principal_id AND dpu.type = N'S'
                WHERE dpr.name = @RoleName AND dpu.name = @UserName
                """,
            _=>throw new NotSupportedException("ロール操作が SQL Server で対応していません。"),
        };
        var (command,success,failure)=operation==SqlServerRoleMaintenance.CreateRoleIfMissing
            ?("N'CREATE ROLE ' + QUOTENAME(@RoleName) + N';'","N'Role ' + @RoleName + N' created'","N'Unable to create role ' + @RoleName")
            :("N'ALTER ROLE ' + QUOTENAME(@RoleName) + N' ADD MEMBER ' + QUOTENAME(@UserName) + N';'",
                "N'User ' + @UserName + N' added to role ' + @RoleName","N'Unable to add user ' + @UserName + N' to role ' + @RoleName");
        return $"""
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                IF NOT EXISTS ({check})
                BEGIN
                    BEGIN TRY
                        DECLARE @SQL nvarchar(max) = {command};
                        EXECUTE (@SQL);
                        PRINT {success};
                    END TRY
                    BEGIN CATCH
                        PRINT {failure};
                        THROW;
                    END CATCH;
                END;
            END;
            """;
    }
}
