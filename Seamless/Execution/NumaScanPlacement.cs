using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Seamless.Execution;

internal sealed class NumaScanPlacement{
    internal readonly record struct Node(ushort Id,nuint Mask);
    private readonly Node[] nodes;
    private readonly int[] capacities;

    internal NumaScanPlacement(IEnumerable<nuint> masks):this(masks.Select((mask,id)=>new Node(checked((ushort)id),mask))){}

    internal NumaScanPlacement(IEnumerable<Node> nodes){
        this.nodes=nodes.OrderByDescending(node=>BitOperations.PopCount((ulong)node.Mask)).ThenBy(node=>node.Id).ToArray();
        this.capacities=this.nodes.Select(node=>BitOperations.PopCount((ulong)node.Mask)).ToArray();
        nuint seen=0;
        var ids=new HashSet<ushort>();
        foreach(var node in this.nodes){
            var mask=node.Mask;
            if(mask==0||(seen&mask)!=0){throw new ArgumentException("NUMA CPU masks must be nonempty and disjoint.",nameof(nodes));}
            if(!ids.Add(node.Id)){throw new ArgumentException("NUMA node IDs must be distinct.",nameof(nodes));}
            seen|=mask;
        }
        if(this.nodes.Length<2){throw new ArgumentException("A NUMA scan requires at least two usable nodes.",nameof(nodes));}
        this.Capacity=BitOperations.PopCount((ulong)seen);
    }

    internal nuint[] Assign(int workers){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workers);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(workers,this.Capacity);
        var assigned=new int[this.nodes.Length];
        var result=new nuint[workers];
        for(var i=0;i<workers;i++){
            var node=i;
            if(i>=this.nodes.Length){
                node=Enumerable.Range(0,this.nodes.Length).Where(index=>assigned[index]<this.capacities[index])
                    .MinBy(index=>(double)(assigned[index]+1)/this.capacities[index]);
            }
            assigned[node]++;
            result[i]=this.nodes[node].Mask;
        }
        return result;
    }

    internal nuint[] Assign(int workers,ReadOnlySpan<int> nodeSamples,int sampledReads,bool preferReduced=false){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workers);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(workers,this.Capacity);
        Span<int> weights=stackalloc int[this.nodes.Length];
        int matched=0,mostObserved=-1;
        for(var index=0;index<this.nodes.Length;index++){
            var id=this.nodes[index].Id;
            var samples=id<nodeSamples.Length?nodeSamples[id]:0;
            matched+=samples;
            weights[index]=samples+1;
            if(mostObserved<0||weights[index]>weights[mostObserved]){mostObserved=index;}
        }
        if(matched<8||matched*2<sampledReads){
            var spread=this.Assign(workers);
            Array.Sort(spread);
            return spread;
        }
        var localCapacity=this.capacities[mostObserved];
        if(preferReduced&&localCapacity<workers&&(weights[mostObserved]-1)*4>=sampledReads*3){
            var local=new nuint[localCapacity];
            local.AsSpan().Fill(this.nodes[mostObserved].Mask);
            return local;
        }

        Span<int> assigned=stackalloc int[this.nodes.Length];
        assigned.Clear();
        for(var worker=0;worker<workers;worker++){
            var best=-1;
            for(var node=0;node<this.nodes.Length;node++){
                if(assigned[node]>=this.capacities[node]){continue;}
                if(best<0||weights[node]*(assigned[best]+1)>weights[best]*(assigned[node]+1)){best=node;}
            }
            assigned[best]++;
        }
        var result=new nuint[workers];
        var offset=0;
        for(var node=0;node<this.nodes.Length;node++){
            result.AsSpan(offset,assigned[node]).Fill(this.nodes[node].Mask);
            offset+=assigned[node];
        }
        Array.Sort(result);
        return result;
    }

    internal int Capacity{get;}

    internal static NumaScanPlacement? Discover(){
        var allowed=AllowedWindowsProcessors();
        var nodes=new SortedDictionary<ushort,nuint>();
        while(allowed!=0){
            var number=(byte)BitOperations.TrailingZeroCount((ulong)allowed);
            var cpu=new ProcessorNumber{Number=number};
            if(!GetNumaProcessorNodeEx(in cpu,out var node)||node==ushort.MaxValue){return null;}
            var bit=(nuint)1<<number;
            nodes[node]=nodes.GetValueOrDefault(node)|bit;
            allowed&=allowed-1;
        }
        if(nodes.Count<2){return null;}
        return new(nodes.Select(pair=>new Node(pair.Key,pair.Value)));
    }

    internal static nuint AllowedWindowsProcessors(){
        if(!OperatingSystem.IsWindows()||!Environment.Is64BitProcess||GetActiveProcessorGroupCount()!=1||
            !GetProcessAffinityMask(GetCurrentProcess(),out var processMask,out _)){return 0;}
        return processMask;
    }

    internal static TResult RunOnNode<TResult>(nuint mask,Func<TResult> chunk){
        var thread=GetCurrentThread();
        if(!GetThreadGroupAffinity(thread,out var affinity)){throw new NumaPlacementUnavailableException(new Win32Exception());}
        var target=mask&affinity.Mask;
        if(target==0||affinity.Group!=0){throw new NumaPlacementUnavailableException();}
        if(target==affinity.Mask){return chunk();}
        var previous=SetThreadAffinityMask(thread,target);
        if(previous==0){throw new NumaPlacementUnavailableException(new Win32Exception());}
        try{return chunk();}
        finally{if(SetThreadAffinityMask(thread,previous)==0){throw new Win32Exception();}}
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorNumber{public ushort Group;public byte Number;public byte Reserved;}
    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity{public nuint Mask;public ushort Group;public ushort Reserved0,Reserved1,Reserved2;}
    [DllImport("kernel32.dll")]private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")]private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")]private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(IntPtr process,out nuint processMask,out nuint systemMask);
    [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNumaProcessorNodeEx(in ProcessorNumber processor,out ushort node);
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadGroupAffinity(IntPtr thread,out GroupAffinity affinity);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern nuint SetThreadAffinityMask(IntPtr thread,nuint mask);
}

internal sealed class NumaPlacementUnavailableException(Exception? inner=null):
    InvalidOperationException("The NUMA scan worker cannot use its assigned node.",inner){}
