namespace Seamless.Management.Components;

public partial class コア間経路図{
    private string バス候補(){
        // 代表 CPU の全組を比較し、実測域が交差しない境界だけを候補にする。
        var representatives=this.計測待ち.Where(pair=>pair.SourceCore!=pair.DestinationCore)
            .DistinctBy(pair=>(pair.SourceCore,pair.DestinationCore)).ToArray();
        if(representatives.Length==0){return "判定保留";}
        var cores=representatives.SelectMany(pair=>new[]{pair.SourceCore,pair.DestinationCore}).Distinct().ToArray();
        if(cores.Length<4||representatives.Length!=cores.Length*(cores.Length-1)/2){return "判定保留";}
        var indices=cores.Select((core,index)=>(core,index)).ToDictionary(item=>item.core,item=>item.index);
        var edges=new List<(int Source,int Destination,double Lower,double Upper)>();
        var provisional=false;
        foreach(var pair in representatives){
            if(!this.自動結果.TryGetValue((pair.Source,pair.Destination),out var measurement)||
                measurement.LatencyWindow is not {} window){continue;}
            provisional|=window.Provisional;
            var value=measurement.RoundTripNanoseconds;
            var variation=value*window.BatchVariationPercent/100;
            edges.Add((indices[pair.SourceCore],indices[pair.DestinationCore],Math.Max(0,value-variation),value+variation));
        }
        edges.Sort((left,right)=>left.Lower.CompareTo(right.Lower));
        var neighbors=Enumerable.Range(0,cores.Length).Select(_=>new HashSet<int>()).ToArray();
        var upper=0d;
        var candidates=new List<string>();
        for(var index=0;index<edges.Count-1;index++){
            var edge=edges[index];
            neighbors[edge.Source].Add(edge.Destination);
            neighbors[edge.Destination].Add(edge.Source);
            upper=Math.Max(upper,edge.Upper);
            if(upper>=edges[index+1].Lower||index+1<cores.Length||neighbors.Any(node=>node.Count is <2 or >4)){continue;}
            var shape=接続形状(neighbors);
            if(shape is not null){candidates.Add($"{shape} 候補（近接組の遅延上限 {upper:N1} ns）");}
        }
        if(candidates.Count==0){return $"判定保留（代表 CPU {edges.Count} / {representatives.Length} 組を計測）";}
        var confidence=provisional||edges.Count<representatives.Length||candidates.Count>1?"暫定・確度低":"推定";
        return $"{confidence} · {string.Join("／",candidates.Distinct())}（代表 CPU {edges.Count} / {representatives.Length} 組を計測）";
    }

    private string? 近接候補(){
        if(this.実測.Count==0){return null;}
        var nearest=this.実測.MinBy(item=>item.Value.RoundTripNanoseconds);
        return $"近接候補（暫定・確度低） · {this.名前(nearest.Key.Source)} ↔ {this.名前(nearest.Key.Destination)} · "+
            $"往復 {nearest.Value.RoundTripNanoseconds:N2} ns（計測済みのコア間で最短）";
    }

    internal static string? 接続形状(HashSet<int>[] neighbors){
        var distances=Enumerable.Range(0,neighbors.Length).Select(DistancesFrom).ToArray();
        if(distances[0].Contains(-1)){return null;}
        var corners=Enumerable.Range(0,neighbors.Length).Where(node=>neighbors[node].Count==2).ToArray();
        if(corners.Length==neighbors.Length){return corners.Length==4?null:"リング";}
        if(corners.Length!=4){return null;}
        var origin=corners[0];
        foreach(var corner in corners.Skip(1)){
            var width=distances[origin][corner];
            var points=new HashSet<(int X,int Y)>();
            var coordinates=new (int X,int Y)[neighbors.Length];
            for(var node=0;node<neighbors.Length;node++){
                var numerator=distances[origin][node]-distances[corner][node]+width;
                var x=numerator/2;
                var y=distances[origin][node]-x;
                if(numerator%2!=0||x<0||x>width||y<0||!points.Add((x,y))){break;}
                coordinates[node]=(x,y);
            }
            if(points.Count!=neighbors.Length){continue;}
            var height=points.Max(point=>point.Y);
            if(width<1||height<1||(width+1)*(height+1)!=neighbors.Length){continue;}
            var grid=true;
            for(var node=0;node<neighbors.Length&&grid;node++){
                var (x,y)=coordinates[node];
                var expectedDegree=(x>0?1:0)+(x<width?1:0)+(y>0?1:0)+(y<height?1:0);
                grid=neighbors[node].Count==expectedDegree&&neighbors[node].All(next=>
                    Math.Abs(coordinates[next].X-x)+Math.Abs(coordinates[next].Y-y)==1);
            }
            if(grid){return $"メッシュ {width+1}×{height+1}";}
        }
        return null;

        int[] DistancesFrom(int start){
            var distance=Enumerable.Repeat(-1,neighbors.Length).ToArray();
            var pending=new Queue<int>();
            distance[start]=0;
            pending.Enqueue(start);
            while(pending.TryDequeue(out var node)){
                foreach(var next in neighbors[node].Where(next=>distance[next]<0)){
                    distance[next]=distance[node]+1;
                    pending.Enqueue(next);
                }
            }
            return distance;
        }
    }
}
