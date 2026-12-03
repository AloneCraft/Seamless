using System.Globalization;
using System.Numerics;
using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal static class SqlServerSequenceCatalogReader{
    private const string Query="""
        SELECT SCHEMA_NAME(s.schema_id),s.name,t.name,SCHEMA_NAME(t.schema_id),t.is_user_defined,s.precision,
            CONVERT(varchar(40),CONVERT(decimal(38,0),s.start_value)),
            CONVERT(varchar(40),CONVERT(decimal(38,0),s.[increment])),
            CONVERT(varchar(40),CONVERT(decimal(38,0),s.minimum_value)),
            CONVERT(varchar(40),CONVERT(decimal(38,0),s.maximum_value)),
            s.is_cycling,s.is_cached,s.cache_size,s.is_exhausted,
            CONVERT(varchar(40),CONVERT(decimal(38,0),s.current_value)),
            CONVERT(varchar(40),CONVERT(decimal(38,0),s.last_used_value))
        FROM sys.sequences s JOIN sys.types t ON t.user_type_id=s.user_type_id
        ORDER BY SCHEMA_NAME(s.schema_id),s.name;
        """;

    internal static async Task<SqlSequenceDefinition[]> ReadAsync(SqlConnection connection,CancellationToken cancellationToken){
        await using var command=new SqlCommand(Query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var sequences=new List<SqlSequenceDefinition>();
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var schema=reader.GetString(0);
            var name=reader.GetString(1);
            var options=new SqlSequenceOptions(reader.GetString(2),reader.GetBoolean(4)?reader.GetString(3):null,reader.GetByte(5),
                reader.GetString(6),reader.GetString(7),reader.GetString(8),reader.GetString(9),reader.GetBoolean(10),reader.GetBoolean(11),
                reader.IsDBNull(12)?null:reader.GetInt32(12));
            var position=new SqlSequencePosition(reader.GetString(14),reader.IsDBNull(15)?null:reader.GetString(15),reader.GetBoolean(13));
            sequences.Add(new(schema,name,options,position));
        }
        return sequences.ToArray();
    }

    internal static (string? Definition,string[] State,string? Issue) Render(SqlSequenceDefinition item){
        if(item.Options is not{} options||item.Position is not{} position){return (null,[],"シーケンスを表す型付き C# 定義がありません。");}
        if(!TryNumber(options.Start,out var start)||!TryNumber(options.Increment,out var increment)||increment.IsZero
            ||!TryNumber(options.Minimum,out var minimum)||!TryNumber(options.Maximum,out var maximum)||minimum>=maximum
            ||start<minimum||start>maximum||options.CacheSize is <=0||(!options.Cache&&options.CacheSize is not null)){
            return (null,[],"シーケンスの開始値・増分・境界またはキャッシュ設定が不正です。");
        }
        var type=options.TypeSchema is{} aliasSchema?SqlServerSchemaScript.Quote(aliasSchema)+"."+SqlServerSchemaScript.Quote(options.TypeName)
            :options.TypeName switch{
                "tinyint" or "smallint" or "int" or "bigint"=>options.TypeName,
                "decimal" or "numeric" when options.Precision is >=1 and <=38=>$"{options.TypeName}({options.Precision},0)",
                _=>null
            };
        if(type is null){return (null,[],"シーケンスの型を SQL Server へ変換できません。");}
        var name=SqlServerSchemaScript.Quote(item.Schema)+"."+SqlServerSchemaScript.Quote(item.Name);
        var cycle=options.Cycle?"CYCLE":"NO CYCLE";
        var cache=!options.Cache?"NO CACHE":options.CacheSize is{} size?"CACHE "+size.ToString(CultureInfo.InvariantCulture):"CACHE";
        var definition=FormattableString.Invariant($"CREATE SEQUENCE {name} AS {type} START WITH {start} INCREMENT BY {increment} MINVALUE {minimum} MAXVALUE {maximum} {cycle} {cache};");
        var (state,issue)=StateStatements(name,start,increment,position);
        return (definition,state,issue);
    }

    private static bool TryNumber(string value,out BigInteger number)=>BigInteger.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out number);

    private static (string[] Statements,string? Issue) StateStatements(string sequence,BigInteger first,BigInteger step,SqlSequencePosition position){
        var (current,last,exhausted)=position;
        if(exhausted){return ([],"元の採番は上限または下限に達していて、同じ状態へ戻せない。");}
        if(TryNumber(current,out var currentValue)&&currentValue==first&&last is null){return ([],null);}
        bool TryPosition(string value,out long position){
            if(!TryNumber(value,out var parsed)){position=0;return false;}
            var index=BigInteger.DivRem(parsed-first,step,out var remainder);
            if(!remainder.IsZero||index<0||index>=long.MaxValue){position=0;return false;}
            position=(long)index;
            return true;
        }
        var lastPosition=0L;
        if(!TryPosition(current,out var currentPosition)||last is not null&&(!TryPosition(last,out lastPosition)||lastPosition>currentPosition)){
            return ([],"開始値から現在の採番位置を再現できない。周期の折り返しなどが考えられる。");
        }
        // RESTART WITH を使うと元の START WITH まで変わる。復元先で範囲を取得し、最後に単発採番した位置も残す。
        var statements=new List<string>();
        void Reserve(long count){
            if(count==0){return;}
            var sequenceLiteral=sequence.Replace("'","''",StringComparison.Ordinal);
            statements.Add($"DECLARE @first sql_variant; EXEC sys.sp_sequence_get_range @sequence_name=N'{sequenceLiteral}', @range_size={count.ToString(CultureInfo.InvariantCulture)}, @range_first_value=@first OUTPUT;");
        }
        if(last is null){Reserve(currentPosition+1);}
        else{
            Reserve(lastPosition);
            statements.Add($"DECLARE @last sql_variant; SELECT @last=NEXT VALUE FOR {sequence};");
            Reserve(currentPosition-lastPosition);
        }
        return (statements.ToArray(),null);
    }
}
