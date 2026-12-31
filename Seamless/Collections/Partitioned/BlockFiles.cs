using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 塊のあるファイルの入口。溢れた塊の一時ファイルと、保存したファイルを、1つの場所の番号で読む。
/// 場所の番号は、下の48ビットがファイルの中の位置、その上がファイルの順番。順番の0は一時ファイル。
/// 保存したファイルは、指している塊と読んでいる人がいなくなるまで閉じない。複数のスレッドから使ってよい。
/// </summary>
internal sealed class BlockFiles(string directory,ResourceBudget budget):IDisposable{
    private const int PositionBits=48;
    private const long PositionMask=(1L<<PositionBits)-1;
    private const int LargestCount=(1<<(63-PositionBits))-1;
    private readonly object gate=new();
    private readonly SpillFile spill=new(directory,budget);
    /// <summary>保存したファイル。錠を持たずに読む人がいるので、変えるときは配列を作り直す。</summary>
    private RowsFile?[] saved=[];
    internal string SpillPath=>this.spill.Path;
    internal long Write(ReadOnlySpan<byte> data,int size)=>this.spill.Write(data,size);
    internal bool HasRoom(int size)=>this.spill.HasRoom(size);
    internal static bool IsSaved(long at)=>at>>PositionBits!=0;
    /// <summary>保存したファイルの中の位置。</summary>
    internal static long PositionOf(long at)=>at&PositionMask;
    internal RowsFile FileOf(long at)=>Volatile.Read(ref this.saved)[(int)(at>>PositionBits)-1]!;
    internal void Read(Span<byte> to,long at){
        if(QueryStorageReadProbe.Current is {} probe){
            this.ReadObserved(probe,to,at);
        }else{
            this.ReadBytes(to,at);
        }
    }
    private void ReadBytes(Span<byte> to,long at){
        if(IsSaved(at)){
            this.FileOf(at).Read(to,PositionOf(at));
        }else{
            this.spill.Read(to,at);
        }
    }
    /// <summary>診断のために、読んだ量と時間を記録しながら読む。</summary>
    private void ReadObserved(QueryStorageReadProbe probe,Span<byte> to,long at){
        var read=probe.Issue(IsSaved(at)?this.FileOf(at).Path:this.spill.Path,PositionOf(at),to.Length);
        var succeeded=false;
        try{
            this.ReadBytes(to,at);
            succeeded=true;
        }finally{
            read.Complete(succeeded);
        }
    }
    /// <summary>表の錠を離した後も塊を読めるように、<see cref="Release"/> を呼ぶまで場所を手放さない。</summary>
    internal void Hold(long at){
        if(IsSaved(at)){
            this.Use(at,1);
        }else{
            this.spill.Hold(at);
        }
    }
    internal void Release(long at){
        if(IsSaved(at)){
            this.Use(at,-1);
        }else{
            this.spill.Release(at);
        }
    }
    /// <summary>塊が要らなくなった。</summary>
    internal void Free(long at,int size){
        if(IsSaved(at)){
            this.Use(at,-1);
        }else{
            this.spill.Free(at,size);
        }
    }
    /// <summary>保存したファイルの中の塊を指し始める。</summary>
    /// <returns>場所の番号。</returns>
    internal long Point(RowsFile file,long at){
        this.Use(file.Base,1);
        return file.Base|at;
    }
    private void Use(long at,int change){
        lock(this.gate){
            this.FileOf(at).Users+=change;
        }
    }
    internal void Add(RowsFile file){
        lock(this.gate){
            var at=Array.IndexOf(this.saved,null);
            if(at<0){
                at=this.saved.Length;
            }else{
            }
            if(at>=LargestCount){
                throw new InvalidOperationException("The table cannot use more saved files.");
            }else{
            }
            var next=new RowsFile?[Math.Max(this.saved.Length,at+1)];
            this.saved.CopyTo(next,0);
            next[at]=file;
            file.Base=(at+1L)<<PositionBits;
            Volatile.Write(ref this.saved,next);
        }
    }
    /// <summary>閉じて、一覧から外す。ファイルは消さない。</summary>
    internal void Close(RowsFile file){
        lock(this.gate){
            var next=(RowsFile?[])this.saved.Clone();
            next[Array.IndexOf(next,file)]=null;
            Volatile.Write(ref this.saved,next);
            file.Dispose();
        }
    }
    /// <summary>もう誰も使わず、<paramref name="kept"/> にもない保存したファイルを消す。消せなければ、次の機会にやり直す。</summary>
    internal void DeleteUnused(IReadOnlySet<long> kept){
        lock(this.gate){
            for(var i=0;i<this.saved.Length;i++){
                if(this.saved[i] is {Users:0} file&&!kept.Contains(file.Number)&&file.TryDelete()){
                    var next=(RowsFile?[])this.saved.Clone();
                    next[i]=null;
                    Volatile.Write(ref this.saved,next);
                }else{
                }
            }
        }
    }
    /// <summary>まだ閉じていない、保存したファイル。</summary>
    internal RowsFile? Find(long number){
        lock(this.gate){
            return this.saved.FirstOrDefault(file=>file?.Number==number);
        }
    }
    public void Dispose(){
        this.spill.Dispose();
        foreach(var file in this.saved){
            file?.Dispose();
        }
    }
}
