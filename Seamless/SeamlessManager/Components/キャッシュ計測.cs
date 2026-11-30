namespace Seamless.Management.Components;

public sealed record キャッシュ推定(string 表示,string 根拠,string[] 接続コア,bool 暫定か=false,PhysicalCacheProbeReading[]? 試料=null,(int 下,int 上)? 境界=null);

internal sealed class キャッシュ計測{
    internal sealed record 枠(string キャッシュID,string コアID,PhysicalCacheProbeRequest 要求,bool 代表か,int 比率,bool 範囲外か=false,bool 性能専用か=false,bool 境界詳細か=false);
    private sealed record 対象(ResourceLane キャッシュ,(string コアID,string CPU)[] 構成員,int 容量,bool 命令か);
    private readonly 対象[] 対象一覧;
    private readonly int 全コア数;
    private readonly HashSet<string> 許可集合;
    private readonly List<枠> 未完了=[];
    private readonly Dictionary<枠,PhysicalCacheProbeReading> 観測=[];

    internal キャッシュ計測(ResourceLane[] コア,ResourceLane[] キャッシュ,string[] 許可CPU){
        var 許可=許可CPU.ToHashSet(StringComparer.Ordinal);
        this.許可集合=許可;
        this.全コア数=コア.Length;
        var 物理対応=コア.SelectMany(個体=>CPU一覧(個体).Select(CPU=>(個体.Id,CPU))).ToArray();
        this.対象一覧=キャッシュ.Select(個体=>{
            var 所属=CPU一覧(個体).ToHashSet(StringComparer.Ordinal);
            var 容量=int.TryParse(個体.Topology?.GetValueOrDefault("CacheSize"),out var 値)?値:0;
            return new 対象(個体,物理対応.Where(項目=>所属.Contains(項目.CPU)).ToArray(),容量,個体.Label=="L1 命令");
        }).ToArray();
        var 代表種別=new HashSet<(string,int)>();
        foreach(var 対象 in this.対象一覧.OrderBy(対象=>対象.キャッシュ.Label,StringComparer.Ordinal)){
            var メンバー=対象.構成員.Where(項目=>許可.Contains(項目.CPU)).ToArray();
            if(対象.容量<16*1024||対象.容量>(対象.命令か?160*1024:80*1024*1024)||メンバー.Length==0){continue;}
            var 起点=メンバー[0];
            var 代表か=代表種別.Add((対象.キャッシュ.Label,対象.容量));
            for(var 試行=0;試行<2;試行++){
                foreach(var 比率 in new[]{50,80,120,160}){
                    this.未完了.Add(new(対象.キャッシュ.Id,起点.コアID,
                        new(起点.CPU,サイズ(対象.容量,比率),対象.命令か,Trial:試行),代表か,比率));
                }
                if(代表か&&対象.容量>=32*1024){
                    foreach(var 比率 in new[]{90,110}){
                        this.未完了.Add(new(対象.キャッシュ.Id,起点.コアID,
                            new(起点.CPU,サイズ(対象.容量,比率),対象.命令か,Trial:試行),false,比率));
                    }
                }
            }
            foreach(var 構成コア in メンバー.Skip(1)){
                this.未完了.Add(new(対象.キャッシュ.Id,構成コア.コアID,
                    new(構成コア.CPU,サイズ(対象.容量,50),対象.命令か),false,50,性能専用か:true));
            }
            // For L2/L3 use one logical CPU per other physical core. For L1, keep the SMT sibling.
            var 相手一覧=対象.キャッシュ.Label.StartsWith("L1 ",StringComparison.Ordinal)
                ?メンバー.Skip(1):メンバー.Where(項目=>項目.コアID!=起点.コアID).DistinctBy(項目=>項目.コアID);
            IEnumerable<(string コアID,string CPU)> 外側=対象.キャッシュ.Label.StartsWith("L2 ",StringComparison.Ordinal)&&対象.構成員.Select(項目=>項目.コアID).Distinct().Count()>1
                ?物理対応.Where(項目=>許可.Contains(項目.CPU)&&対象.構成員.All(内側=>内側.コアID!=項目.Id)).Take(1).Select(項目=>(コアID:項目.Id,項目.CPU))
                :[];
            var 内側CPU=メンバー.Select(項目=>項目.CPU).ToHashSet(StringComparer.Ordinal);
            if(相手一覧.Any()){
                for(var 試行=0;試行<2;試行++){
                    this.未完了.Add(new(対象.キャッシュ.Id,起点.コアID,
                        new(起点.CPU,サイズ(対象.容量,70),対象.命令か,Trial:試行),false,70,性能専用か:true));
                }
            }
            foreach(var 相手 in 相手一覧.Concat(外側)){
                for(var 試行=0;試行<2;試行++){
                    foreach(var 比率 in new[]{20,85}){
                        this.未完了.Add(new(対象.キャッシュ.Id,相手.コアID,
                            new(起点.CPU,サイズ(対象.容量,70),対象.命令か,相手.CPU,サイズ(対象.容量,比率),Trial:試行),false,比率,
                            範囲外か:!内側CPU.Contains(相手.CPU)));
                    }
                }
            }
        }
        var L3=this.対象一覧.Where(対象=>対象.キャッシュ.Label.StartsWith("L3 ",StringComparison.Ordinal))
            .Select(対象=>対象.キャッシュ.Id).ToHashSet(StringComparer.Ordinal);
        this.未完了=this.未完了.OrderBy(試料=>試料.代表か?0:試料.要求.PressureProcessor is null?1:2)
            .ThenBy(試料=>試料.要求.Trial).ThenBy(試料=>試料.比率)
            .ThenBy(試料=>!L3.Contains(試料.キャッシュID)).ToList();
    }

    internal bool 残りありか=>this.未完了.Count>0;
    internal bool 代表が残るか=>this.未完了.Count>0&&this.未完了[0].代表か;
    internal 枠? 次=>this.未完了.Count>0?this.未完了[0]:null;
    internal int 済み=>this.観測.Count;
    internal int 合計=>this.観測.Count+this.未完了.Count;

    internal void 記録(枠 試料,PhysicalCacheProbeReading 値){
        this.観測.Add(試料,値);
        this.未完了.RemoveAt(0);
        if(試料.要求.PressureProcessor is not null||試料.性能専用か){return;}
        var 対象=this.対象一覧.FirstOrDefault(item=>item.キャッシュ.Id==試料.キャッシュID);
        if(対象 is null||!対象.キャッシュ.Label.StartsWith("L3 ",StringComparison.Ordinal)){return;}
        if(this.未完了.Any(item=>item.キャッシュID==試料.キャッシュID&&item.要求.PressureProcessor is null&&!item.性能専用か)){return;}
        var 単独=this.観測.Where(item=>item.Key.キャッシュID==試料.キャッシュID&&item.Key.要求.PressureProcessor is null&&!item.Key.性能専用か).ToArray();
        var 境界=実測境界(単独);
        if(境界 is not {} range){return;}
        var 詳細数=単独.Count(item=>item.Key.境界詳細か);
        if(詳細数<6&&range.上>range.下*1.10){
            var 中点=(int)(Math.Sqrt((double)range.下*range.上)/4096)*4096;
            if(中点>range.下&&中点<range.上&&!単独.Any(item=>item.Key.要求.Bytes==中点)){
                for(var trial=0;trial<2;trial++){
                    this.未完了.Insert(trial,試料 with{要求=試料.要求 with{Bytes=中点,Trial=trial},代表か=false,境界詳細か=true});
                }
                return;
            }
        }
        foreach(var core in 対象.構成員.Where(item=>this.許可集合.Contains(item.CPU)).DistinctBy(item=>item.コアID)){
            if(core.コアID==試料.コアID){continue;}
            this.未完了.Insert(0,new(試料.キャッシュID,core.コアID,new(core.CPU,range.上),false,160,性能専用か:true));
            this.未完了.Insert(0,new(試料.キャッシュID,core.コアID,new(core.CPU,range.下),false,80,性能専用か:true));
        }
    }

    private static (int 下,int 上)? 実測境界(KeyValuePair<枠,PhysicalCacheProbeReading>[] 試料){
        var 一方=境目(試料,0,false);
        var 他方=境目(試料,1,false);
        return 一方 is {} a&&他方 is {} b&&Math.Max(a.下,b.下)<Math.Min(a.上,b.上)
            ?(Math.Max(a.下,b.下),Math.Min(a.上,b.上)):null;
    }

    internal (string キャッシュID,string キャッシュ名,string コアID,int 容量,PhysicalCacheProbeReading? 実測)[] 性能一覧(){
        var samples=this.観測.Where(item=>item.Key.要求.PressureProcessor is null&&item.Key.比率==50)
            .ToLookup(item=>(item.Key.キャッシュID,item.Key.コアID));
        return this.対象一覧
            .SelectMany(item=>item.構成員.DistinctBy(core=>core.コアID).Select(core=>(
                item.キャッシュ.Id,item.キャッシュ.Label,core.コアID,item.容量,samples[(item.キャッシュ.Id,core.コアID)]
                    .Select(sample=>sample.Value).FirstOrDefault(sample=>sample.State=="Measured")))).ToArray();
    }

    internal IReadOnlyDictionary<string,PhysicalCacheProbeReading[]> OS構成の実測()=>this.観測
        .Where(item=>!item.Key.範囲外か&&item.Value.State=="Measured"&&item.Value.Window is not null)
        .GroupBy(item=>item.Key.キャッシュID,StringComparer.Ordinal)
        .ToDictionary(group=>group.Key,group=>group.Select(item=>item.Value).ToArray(),StringComparer.Ordinal);

    internal IReadOnlyDictionary<string,キャッシュ推定> 推定(){
        var 答え=new Dictionary<string,キャッシュ推定>(StringComparer.Ordinal);
        var 保存済み=this.観測.ToLookup(項目=>項目.Key.キャッシュID,StringComparer.Ordinal);
        var 残り=this.未完了.ToLookup(項目=>項目.キャッシュID,StringComparer.Ordinal);
        foreach(var 対象 in this.対象一覧){
            var 個体=対象.キャッシュ;
            var 観測=保存済み[個体.Id].ToArray();
            var 単独=観測.Where(項目=>項目.Key.要求.PressureProcessor is null&&!項目.Key.性能専用か).ToArray();
            var 境目0=境目(単独,0,対象.命令か);
            var 境目1=境目(単独,1,対象.命令か);
            (int 下,int 上)? 暫定区間=null;
            if(境目0 is null&&境目1 is null){
                暫定区間=粗い候補(単独,120,対象.命令か?1.08:1.12);
                if(暫定区間 is null&&個体.Label.StartsWith("L3 ",StringComparison.Ordinal)){
                    // A gradual fall out of L3 may only be evident at the largest footprint.
                    暫定区間=粗い候補(単独,160,1.15);
                }
            }
            var 残存=残り[個体.Id].Any();
            var 試料一覧=観測.Where(項目=>!項目.Key.性能専用か).Select(項目=>項目.Value).ToArray();
            if(境目0 is null&&境目1 is null&&暫定区間 is null){
                var 状態=残存?"推定待ち":観測.Length==0?"未計測":"判定保留";
                答え[個体.Id]=new(状態,状態,[],試料:試料一覧);
                continue;
            }
            var 境目値=境目0??境目1??暫定区間!.Value;
            var 再現=false;
            if(境目0 is {} 一方&&境目1 is {} 他方){
                var 共通区間=(下:Math.Max(一方.下,他方.下),上:Math.Min(一方.上,他方.上));
                再現=共通区間.下<共通区間.上;
                境目値=再現?共通区間:(Math.Min(一方.下,他方.下),Math.Max(一方.上,他方.上));
            }
            var 接続=new HashSet<string>(StringComparer.Ordinal){単独[0].Key.コアID};
            var 共有確認数=0;
            var 外側未確認=残り[個体.Id].Any(試料=>試料.範囲外か);
            var 外側競合=観測.Where(項目=>項目.Key.範囲外か).GroupBy(項目=>項目.Key.要求.PressureProcessor)
                .Any(相手=>競合する(相手.ToArray()));
            foreach(var 相手 in 観測.Where(項目=>項目.Key.要求.PressureProcessor is not null&&!項目.Key.範囲外か).GroupBy(項目=>項目.Key.要求.PressureProcessor)){
                var 試料=相手.ToArray();
                if(暫定区間 is not null||外側競合||!競合する(試料)){continue;}
                共有確認数++;
                接続.Add(試料[0].Key.コアID);
            }
            var 対象コア数=対象.構成員.Select(項目=>項目.コアID).Distinct().Count();
            var 共有試験数=個体.Label.StartsWith("L1 ",StringComparison.Ordinal)?対象.構成員.Length-1:対象コア数-1;
            var 確度=再現&&!外側未確認&&!外側競合&&共有確認数>=共有試験数?"推定":"暫定";
            var 全体=個体.Label.StartsWith("L3 ",StringComparison.Ordinal)&&確度=="推定"&&接続.Count==this.全コア数
                ?" · 全コア共有候補":"";
            var 単位=境目値.上>=1024*1024?"MiB":"KiB";
            var 換算=単位=="MiB"?1024d*1024:1024d;
            var 表示=$"{境目値.下/換算:0.#}–{境目値.上/換算:0.#} {単位}";
            var 対照=外側競合?" · 範囲外でも競合を観測":外側未確認?" · 範囲外の対照を計測待ち":"";
            答え[個体.Id]=new(表示,$"{確度} · 有効容量 {表示} · {接続.Count}/{対象コア数} コア · 共有試験 {共有確認数}/{共有試験数}{全体}{対照}",[..接続],確度=="暫定",試料一覧,境目値);
        }
        return 答え;
    }

    private static (int 下,int 上)? 粗い候補(KeyValuePair<枠,PhysicalCacheProbeReading>[] 試料,int 上側比率,double 閾値){
        var 比較=試料.Where(項目=>!項目.Key.境界詳細か&&(項目.Key.比率==80||項目.Key.比率==上側比率)).GroupBy(項目=>項目.Key.要求.Trial)
            .Select(試行=>試行.OrderBy(項目=>項目.Key.比率).Select(項目=>項目.Value).ToArray()).ToArray();
        if(比較.Length!=2){return null;}
        var 比率の積=1d;
        foreach(var 条件 in 比較){
            if(条件.Length!=2||条件[0].NanosecondsPerStep is not >0||条件[1].NanosecondsPerStep is not >0){return null;}
            var 倍率=条件[1].NanosecondsPerStep!.Value/条件[0].NanosecondsPerStep!.Value;
            if(倍率<1.05){return null;}
            比率の積*=倍率;
        }
        // Both layouts show a slowdown. Retain it as preliminary even when the tails or
        // surrounding control points fail stricter checks. This cannot attest to sharing.
        if(Math.Sqrt(比率の積)<閾値){return null;}
        return (比較[0][0].Bytes,比較[0][1].Bytes);
    }

    private static bool 競合する(KeyValuePair<枠,PhysicalCacheProbeReading>[] 試料){
        return 試料.Length==4&&new[]{0,1}.All(試行=>{
            var 比較=試料.Where(項目=>項目.Key.要求.Trial==試行).OrderBy(項目=>項目.Key.比率).ToArray();
            return 比較.Length==2&&比較[0].Value.NanosecondsPerStep is {} 対照&&比較[1].Value.NanosecondsPerStep is {} 負荷
                &&比較.All(項目=>項目.Value.Window is {Provisional:false})&&負荷>対照*1.2;
        });
    }

    private static (int 下,int 上)? 境目(KeyValuePair<枠,PhysicalCacheProbeReading>[] 試料,int 試行,bool 命令か){
        var 安定=試料.Where(項目=>項目.Key.要求.Trial==試行&&項目.Value.Window is {Provisional:false}
            &&項目.Value.NanosecondsPerStep is >0).ToArray();
        var 有効=安定.Where(item=>!item.Key.境界詳細か).ToDictionary(項目=>項目.Key.比率,項目=>項目.Value);
        if(!有効.TryGetValue(50,out var 前方)||!有効.TryGetValue(80,out var 直前点)
            ||!有効.TryGetValue(120,out var 直後点)||!有効.TryGetValue(160,out var 後方点)){return null;}
        // The OS capacity sets the sweep interval. Require the actual transition within
        // the center interval, with neither outer interval explaining the result better.
        var 手前=前方.NanosecondsPerStep!.Value;
        var 直前=直前点.NanosecondsPerStep!.Value;
        var 直後=直後点.NanosecondsPerStep!.Value;
        var 後方=後方点.NanosecondsPerStep!.Value;
        var 倍率=直後/直前;
        var 閾値=命令か?1.08:1.12;
        if(倍率<閾値||倍率<=直前/手前||倍率<=後方/直後||後方<直後*0.9){return null;}
        if(有効.TryGetValue(90,out var 直前詳細)&&有効.TryGetValue(110,out var 直後詳細)
            &&直前詳細.Bytes<直後詳細.Bytes&&直前詳細.NanosecondsPerStep is {} 小&&直後詳細.NanosecondsPerStep is {} 大
            &&大>=小*閾値&&小<=直前*Math.Sqrt(倍率)&&大>=直後/Math.Sqrt(倍率)){
            直前点=直前詳細;
            直後点=直後詳細;
        }
        foreach(var 中間 in 安定.Where(item=>item.Key.境界詳細か).OrderBy(item=>item.Value.Window!.Started)){
            if(中間.Value.Bytes<=直前点.Bytes||中間.Value.Bytes>=直後点.Bytes){continue;}
            var 基準=Math.Sqrt(直前点.NanosecondsPerStep!.Value*直後点.NanosecondsPerStep!.Value);
            if(中間.Value.NanosecondsPerStep!.Value<基準){直前点=中間.Value;}
            else{直後点=中間.Value;}
        }
        return (直前点.Bytes,直後点.Bytes);
    }

    private static int サイズ(int 容量,int 比率)=>Math.Max(4096,(int)((long)容量*比率/100/4096)*4096);

    private static string[] CPU一覧(ResourceLane 個体)=>
        個体.Topology?.GetValueOrDefault("Processors")?.Split(';',StringSplitOptions.RemoveEmptyEntries)??[];
}
