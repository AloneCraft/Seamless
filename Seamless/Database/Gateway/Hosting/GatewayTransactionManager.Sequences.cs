using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Gateway.Hosting;

// 表とは別に作った番号(SQL の SEQUENCE)を出す。番号は、番号の列と同じ記録に、行の取引とは別に確定する。
public sealed partial class GatewayTransactionManager{
    /// <summary>順序の次の番号。取引を取り消しても、出した番号は戻らない。</summary>
    internal object NextSequence(SessionContext session,string database,string schema,string name){
        if(session.Transaction?.Manager==this){return this.AllocateSequence(session,database,schema,name);}
        // 取引の外では、番号のためだけの取引を使う。読み取り中の手続きからも呼べるように、別のつなぎにする。
        using var own=new SessionContext(0,database);
        this.Begin(own);
        try{return this.AllocateSequence(own,database,schema,name);}
        finally{this.Rollback(own);}
    }

    private object AllocateSequence(SessionContext session,string database,string schema,string name){
        var catalog=this.TransactionSchema(session,database).Definition;
        var sequence=catalog.ImportedSqlSequences?.FirstOrDefault(item=>item.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase)&&item.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
            ??throw new SqlQueryException($"Invalid object name '{schema}.{name}'.",208);
        if(sequence is not{Options:{} options,Position:{} position}){throw Unavailable();}
        var type=options.TypeSchema is null?options.TypeName:catalog.ImportedSqlAliases?.Types
            .FirstOrDefault(item=>item.Schema==options.TypeSchema&&item.Name==options.TypeName)?.BaseType.SqlTypeName;
        var identity=SHA256.HashData(Encoding.UTF8.GetBytes(sequence.Schema+"\0"+sequence.Name));
        var databaseId=((InProcessDatabaseAdapter)this.generationRegistry!.Resolve(database).Adapter).Database.Options.GatewayProfile!.DatabaseId;
        var key=new ValueKey(databaseId,"sequence",BinaryPrimitives.ReadInt64BigEndian(identity),BinaryPrimitives.ReadInt64BigEndian(identity.AsSpan(8)));
        using var binding=DatabaseRegistry.EnterSqlSession(session);
        lock(this.valueGate){
            // 1度も使っていない順序は、始まりの番号をそのまま出す。範囲だけを予約した順序は、予約の続きから出す。
            BigInteger? last=this.values.GetValueOrDefault(key) is{} current?new BigInteger(current.Last)
                :position.Last is null&&!position.Exhausted&&position.Current==options.Start?null:Number(position.Current);
            var increment=Number(options.Increment);
            BigInteger next;
            if(last is not{} previous){next=Number(options.Start);}
            else{
                next=previous+increment;
                var (minimum,maximum)=(Number(options.Minimum),Number(options.Maximum));
                if(next>maximum||next<minimum){
                    if(!options.Cycle){throw new SqlQueryException($"The sequence object '{sequence.Name}' has reached its minimum or maximum value. Restart the sequence object to allow new values to be generated.",11728);}
                    next=increment.Sign>0?minimum:maximum;
                }
            }
            object value;
            decimal stored;
            try{
                stored=(decimal)next;
                value=type switch{
                    "tinyint"=>(object)(byte)next,"smallint"=>(short)next,"int"=>(int)next,"bigint"=>(long)next,
                    "decimal" or "numeric"=>stored,_=>throw Unavailable()
                };
            }catch(OverflowException){throw Unavailable();}
            this.PersistValues([new(key,stored,(decimal)increment)],session.CancellationToken);
            return value;
        }

        static BigInteger Number(string text)=>BigInteger.Parse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture);
        SqlQueryException Unavailable()=>new($"The sequence object '{schema}.{name}' is not supported.",40515);
    }

    // 列の既定値が NEXT VALUE FOR だけのとき、その順序。
    private static (string Schema,string Name)? DefaultSequence(ColumnCatalog column){
        var expression=column.DefaultExpression??(column.DefaultDefinition is{} sql&&sql.Contains("NEXT VALUE FOR",StringComparison.OrdinalIgnoreCase)
            ?SqlServerConstraintExpression.Parse(sql,check:false):null);
        return expression is{Operation:SqlConstraintOperation.NextSequence,SequenceSchema:{} schema,SequenceName:{} name}?(schema,name):null;
    }
}
