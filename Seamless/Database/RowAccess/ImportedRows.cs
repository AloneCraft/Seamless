using Seamless.Database.Rdbms;

namespace Seamless.Database;

/// <summary>外の DB から読んだ値の並び(取り込む列の順)から、行を作る。</summary>
internal sealed class ImportedRows<TRow>{
    private readonly GeneratedTableBinding table;
    private readonly RowMembers<TRow> members=RowMembers<TRow>.Current;
    // 行の型の列ごとの、取り込む列の番号。
    private readonly int[] sources;

    internal ImportedRows(GeneratedTableBinding table){
        this.table=table;
        // 手で書いた行は、列の名前が合わなければ、取り込む列と同じ順に並んでいるとみなす。
        if(!typeof(IRowMembers<TRow>).IsAssignableFrom(typeof(TRow))&&this.members.Count==table.Columns.Count&&table.Columns.Any(column=>this.members.IndexOf(column.PropertyName)<0)){
            this.sources=[..Enumerable.Range(0,table.Columns.Count)];
            return;
        }
        foreach(var column in table.Columns){_=this.members.Require(column.PropertyName);}
        this.sources=[..this.members.Names.Take(this.members.Count).Select(name=>{
            for(var index=0;index<table.Columns.Count;index++){if(table.Columns[index].PropertyName==name){return index;}}
            throw new InvalidOperationException($"行の型 {typeof(TRow)} の列 {name} が、取り込む表にありません。");
        })];
    }

    internal TRow Create(object?[] values){
        var ordered=new object?[this.sources.Length];
        for(var index=0;index<ordered.Length;index++){ordered[index]=values[this.sources[index]];}
        var column=0;
        try{return this.members.Create(ordered,ref column);}
        catch(Exception error)when(error is InvalidCastException or FormatException or OverflowException or global::System.Xml.XmlException){
            throw new ImportedValueException(this.table.Columns[this.sources[column]],ordered[column],error);
        }
    }
}

/// <summary>外の DB の値を、列の型へ変えられなかったことを表す。</summary>
internal sealed class ImportedValueException(GeneratedColumnBinding column,object? value,Exception inner):Exception(inner.Message,inner){
    internal GeneratedColumnBinding Column{get;}=column;
    internal object? Value{get;}=value;
}
