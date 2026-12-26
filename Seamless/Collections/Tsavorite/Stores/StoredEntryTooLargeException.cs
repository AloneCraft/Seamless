using System;
using global::Tsavorite.core;

namespace Seamless.Collections.Tsavorite;

/// <summary>保存の形が持てる長さを、1件のキーか値が超えた。</summary>
/// <remarks>超えた長さをそのまま渡すと、記録の見出しで長さがあふれ、「同じキーがある」という違う結果になる。</remarks>
internal sealed class StoredEntryTooLargeException(string? table,bool key,long required)
    :InvalidOperationException((table is null?"":table+": ")+(key
        ?$"保存した形のキーが {required} バイトになります。キーは {RecordDataHeader.MaximumInlineKeySize} バイトまでです。短い番号の列を主キーにし、今のキーの列には一意の索引を付けてください。"
        :$"保存した形の1行が {required} バイトになります。1行は {RecordDataHeader.MaximumInlineValueSize} バイトまでです。大きな値を何行かに分けるか、DB の外へ移してください。")){
    internal static void ThrowIfTooLarge(int keyLength,int valueLength,string? table=null){
        if(keyLength>RecordDataHeader.MaximumInlineKeySize){throw new StoredEntryTooLargeException(table,true,keyLength);}
        if(valueLength>RecordDataHeader.MaximumInlineValueSize){throw new StoredEntryTooLargeException(table,false,valueLength);}
    }
    internal StoredEntryTooLargeException For(string name)=>new(name,key,required);
}
