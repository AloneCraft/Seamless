using Seamless.Database.Query;
namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    internal bool HasNativeIntegerPrimaryKey(string name)=>this.tables.TryGetValue(name,out var table)&&table.IntegerPrimaryKey is not null;
    internal bool TryExecutePointMutation(string name,string column,object key,IReadOnlyDictionary<string,Func<object,object?>>? updates,Func<object,bool>? predicate,SessionContext session,out int count){
        count=0;if(!this.tables.TryGetValue(name,out var table)||table.IntegerPrimaryKey is not{} primary||!primary.Name.Equals(column,StringComparison.OrdinalIgnoreCase)||key is not(byte or short or int or long)){return false;}
        var integer=Convert.ToInt64(key,global::System.Globalization.CultureInfo.InvariantCulture);if(primary.ClrType==typeof(byte)&&integer is>=byte.MinValue and<=byte.MaxValue){key=(byte)integer;}else if(primary.ClrType==typeof(short)&&integer is>=short.MinValue and<=short.MaxValue){key=(short)integer;}else if(primary.ClrType==typeof(int)&&integer is>=int.MinValue and<=int.MaxValue){key=(int)integer;}else if(primary.ClrType==typeof(long)){key=integer;}else{return false;}
        this.PrepareGatewayWrite(session);var found=table.ReadIntegerPoint(this.database,key);if(!found.Found||predicate is not null&&!predicate(found.Row!)){return true;}
        if(updates is null){table.RemoveRecord(this.database,found.Row!);}else{IReadOnlyDictionary<string,object?> values=updates.ToDictionary(static pair=>pair.Key,pair=>pair.Value(found.Row!),StringComparer.OrdinalIgnoreCase);if(this.GatewayTransactions is{} owner){values=owner.CompleteUpdate(session,this,table.Metadata,values);}var updated=table.UpdateRecord(found.Row!,table.MapValues(values));table.SetOrUpdateRecord(this.database,found.Row!,updated);}count=1;return true;
    }
    private sealed partial class TableBinding{
        internal ColumnMetadata? IntegerPrimaryKey{get;private set;}
        private RowMembers? integerKey;
        private void BindIntegerPrimaryKey(){
            if(this.Metadata.PrimaryKey?.Columns.Count!=1||this.keyType is null){return;}
            var column=this.Metadata.Columns.SingleOrDefault(column=>column.Name.Equals(this.Metadata.PrimaryKey.Columns[0].Name,StringComparison.OrdinalIgnoreCase));
            if(column is null||column.IsNullable||column.ComputedDefinition is not null
                ||column.ClrType!=typeof(byte)&&column.ClrType!=typeof(short)&&column.ClrType!=typeof(int)&&column.ClrType!=typeof(long)){return;}
            var key=RowMembers.Of(this.keyType);
            if(key.Count!=1||this.propertyNames[this.Metadata.Columns.ToList().IndexOf(column)]!=key.Names[0]||this.keyType.GetProperty(key.Names[0])?.PropertyType!=column.ClrType){return;}
            this.integerKey=key;
            this.IntegerPrimaryKey=column;
        }
        internal (bool Found,object? Row) ReadIntegerPoint(DatabaseContainer database,object key){
            var row=this.Rows(database).Find(this.integerKey!.Create([key]));
            return (row is not null,row);
        }
    }
}
