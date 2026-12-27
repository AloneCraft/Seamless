using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 更新する列の組。<see cref="Dictionary{TKey,TValue}.Columns"/> か <see cref="Set{TKey,TRecord}.Columns"/> で一度だけ作り、使い回す。
/// 列の場所と、前の値の残し方は、作るときに決まる。
/// </summary>
public sealed class ColumnSet<TRow>{
    /// <summary>固定長の行で、残す量がこれだけ減らなければ、行を丸ごと残す。Benchmark/Experiments/ColumnUpdates で測って決めた。</summary>
    private const int LeastSavedBytes=64;
    internal RowLayout<TRow> Layout{get;}
    /// <summary>固定長の列を写す手順。</summary>
    private readonly SavedPlan plan;
    /// <summary>可変長の列の番号。</summary>
    internal int[] Variables{get;}
    /// <summary>前の値を残す場所。可変長の列は、中身ではなく位置と長さを残す。</summary>
    private readonly KeptRange[] kept;
    private readonly ulong[] mask;
    internal int KeptBytes{get;}
    /// <summary>前の値を列だけで残さず、行を丸ごと残す。</summary>
    internal bool KeepsWholeRow{get;set;}
    internal ColumnSet(RowLayout<TRow> layout,SavedPlan plan,int[] variables,KeptRange[] kept,ulong[] mask){
        this.Layout=layout;
        this.plan=plan;
        this.Variables=variables;
        this.kept=kept;
        this.mask=mask;
        foreach(var range in kept){
            this.KeptBytes+=range.Length;
        }
    }
    /// <param name="rowBytes">固定長の行の長さ。長さの変わる行では0で、いつも列だけを残す。</param>
    /// <param name="hasComputedKey">行の列を変えると、キーが変わることがある。</param>
    internal static ColumnSet<TRow> Create(RowLayout<TRow>? layout,int rowBytes,bool hasComputedKey,Expression<Func<TRow,object?>>[] columns){
        ArgumentNullException.ThrowIfNull(columns);
        if(layout is null){
            throw new NotSupportedException($"The columns of '{typeof(TRow)}' cannot be updated one by one. Update the whole row.");
        }else if(hasComputedKey){
            throw new NotSupportedException($"The key of '{typeof(TRow)}' is computed, so updating some of its columns could change the key. Update the whole row.");
        }else if(columns.Length==0){
            throw new ArgumentException("At least one column is required.",nameof(columns));
        }else{
        }
        var fields=new FieldInfo[columns.Length];
        for(var i=0;i<columns.Length;i++){
            var body=columns[i].Body;
            if(body is UnaryExpression{NodeType:ExpressionType.Convert} convert){
                body=convert.Operand;
            }else{
            }
            if(body is MemberExpression{Expression:ParameterExpression} member&&layout.FieldOf(member.Member) is {} field){
                fields[i]=field;
            }else{
                throw new ArgumentException($"'{columns[i]}' is not a stored column.",nameof(columns));
            }
        }
        var set=layout.Columns(fields);
        set.KeepsWholeRow=rowBytes!=0&&rowBytes-set.KeptBytes<LeastSavedBytes;
        return set;
    }
    /// <summary>固定長の列を、<paramref name="fixedPart"/> から始まる固定長の部分の、前の値の場所へ書く。</summary>
    internal void Write(ref TRow row,ref byte fixedPart)=>this.plan.Write(ref Unsafe.As<TRow,byte>(ref row),ref fixedPart);
    /// <summary>前の値を取り出す。</summary>
    internal unsafe byte[] Keep(byte* row){
        var bytes=new byte[this.KeptBytes];
        var at=0;
        foreach(var range in this.kept){
            new ReadOnlySpan<byte>(row+range.At,range.Length).CopyTo(bytes.AsSpan(at));
            at+=range.Length;
        }
        return bytes;
    }
    /// <summary>残した前の値を、行の写しへ戻す。</summary>
    internal unsafe void Restore(ReadOnlySpan<byte> bytes,byte* row){
        foreach(var range in this.kept){
            bytes[..range.Length].CopyTo(new Span<byte>(row+range.At,range.Length));
            bytes=bytes[range.Length..];
        }
    }
    /// <summary>この組の列を <paramref name="covered"/> に足し、<paramref name="wanted"/> の列が全部そろったら true。</summary>
    internal bool Cover(Span<ulong> covered,ColumnSet<TRow> wanted){
        var all=true;
        for(var i=0;i<covered.Length;i++){
            covered[i]|=this.mask[i];
            all&=(wanted.mask[i]&~covered[i])==0;
        }
        return all;
    }
    internal int MaskLength=>this.mask.Length;
}
