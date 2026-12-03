using System;
using System.Collections.Generic;
using System.IO;
namespace Seamless.Execution;

/// <summary>直列な計画の左枝から右枝に、空にした退避ファイルを1件渡す。</summary>
internal sealed class SequentialTemporaryFiles(ExecutionScope owner,string site):IDisposable{
    private readonly object gate=new();
    private (string Parent,string Path)? idle;
    private bool readingRight;
    private bool disposed;

    internal SequentialTemporaryFiles(ExecutionScope owner):this(owner,"UnionAll"){}

    internal TemporaryFile Create(ExecutionScope scope,string parent){
        string? reusedPath=null;
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            if(this.readingRight&&this.idle is{} previous&&string.Equals(parent,previous.Parent,
                OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)){
                reusedPath=previous.Path;
                this.idle=null;
            }
        }
        var path=reusedPath??owner.AllocateTemporaryFilePath(parent);
        TemporaryFile file;
        try{file=new(scope,path,this,parent,reusedPath is not null);}
        catch{
            if(reusedPath is not null){File.Delete(reusedPath);}
            throw;
        }
        try{
            scope.Own(file);
            if(reusedPath is not null&&QueryProfiler.Current is{} profiler){
                profiler.RecordDecision(new("SequentialTemporaryFile",site,"ReusedFile","LeftBranchDisposed",
                    [new("ReusedFile","Selected","SameDirectory")]));
            }
            return file;
        }catch{file.Dispose();throw;}
    }

    internal IEnumerable<T> ReadRight<T>(Func<IEnumerable<T>> read){
        this.StartRightBranch();
        foreach(var item in read()){yield return item;}
    }

    internal void StartRightBranch(){
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            this.readingRight=true;
        }
    }

    internal bool TryKeep(string parent,string path,FileStream stream){
        lock(this.gate){
            if(this.disposed||this.readingRight||this.idle is not null||owner.CancellationToken.IsCancellationRequested){
                return false;
            }
            try{stream.SetLength(0);}
            catch(IOException){return false;}
            stream.Dispose();
            this.idle=(parent,path);
            return true;
        }
    }

    public void Dispose(){
        lock(this.gate){
            if(this.disposed){return;}
            this.disposed=true;
            if(this.idle is{} previous){File.Delete(previous.Path);}
            this.idle=null;
        }
    }
}
