using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Seamless.Execution;

/// <summary>詳細実行で、生成した入力先をストレージの走査まで渡す。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct QueryScanInput(QueryProfileTarget Target){
    internal const string ActivityName="Seamless.QueryScanInput";
    internal const string TargetTag="query.scan.target";
    private static readonly global::System.Diagnostics.ActivitySource Source=new(ActivityName);

    internal global::System.Diagnostics.Activity? Open()=>Source.StartActivity("Open",global::System.Diagnostics.ActivityKind.Internal,
        global::System.Diagnostics.Activity.Current?.Context??default,[new(TargetTag,this.Target)]);
}

/// <summary>
/// FLinqの生成コードが計測点で呼ぶ口。本体は計測点を型引数(値型)で受け取る1本だけを生成し、
/// 計測しないときは<see cref="NoProbe"/>、計測するときは<see cref="RegionProbe"/>で呼ぶ。
/// JITは値型の型引数ごとに別の機械語を作るので、<see cref="NoProbe"/>の版では空の呼び出しが消える。
/// 計測の段階を増やすときは、この口を実装する値型を足す(本体のコピーは増やさない)。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IQueryProbe{
    /// <summary>計測の対象(集計など)が入力の値を1件受け取った。</summary>
    void Input();

    /// <summary>Whereの述語が一件の判定を終えた。</summary>
    void Where(int index,bool passed){}
    void Where<T>(int index,bool passed,T value)=>this.Where(index,passed);
    void WhereInput(int index){}
    void Flow(string nodeId,bool output,string? upstream){}
    void Flow<T>(string nodeId,bool output,string? upstream,T value)=>this.Flow(nodeId,output,upstream);
    void TerminalInput(string upstream)=>this.Input();
}

/// <summary>計測しないときの口。何もしない。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public struct NoProbe:IQueryProbe{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Input(){}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Where(int index,bool passed){}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Where<T>(int index,bool passed,T value){}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WhereInput(int index){}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Flow(string nodeId,bool output,string? upstream){}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Flow<T>(string nodeId,bool output,string? upstream,T value){}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void TerminalInput(string upstream){}
}

/// <summary>今の区間の計測(<see cref="QueryProfileRegionScope"/>)へ記録する口。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public struct RegionProbe(QueryProfileRegionScope region):IQueryProbe{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Input()=>region.Input();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Where(int index,bool passed)=>region.Where(index,passed);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Where<T>(int index,bool passed,T value)=>region.Where(index,passed,value);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WhereInput(int index)=>region.WhereInput(index);
    /// <summary>直前の計測済み演算から述語に値が渡った時点を記録する。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WhereInput(int index,string upstream)=>region.WhereInput(index,upstream);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Flow(string nodeId,bool output,string? upstream)=>region.Flow(nodeId,output,upstream);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Flow<T>(string nodeId,bool output,string? upstream,T value)=>region.Flow<T>(nodeId,output,upstream,value);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void TerminalInput(string upstream)=>region.Input(upstream);
}
