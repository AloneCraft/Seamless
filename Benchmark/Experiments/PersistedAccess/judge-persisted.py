import collections,gzip,json,pathlib,statistics as st
here=pathlib.Path(__file__); d=collections.defaultdict(lambda:collections.defaultdict(dict)); size=collections.defaultdict(dict)
lines=gzip.open(here.with_name("persisted.jsonl.gz"),"rt",encoding="utf-8")
for line in lines:
    r=json.loads(line); k=r['group']+' '+r['name']; d[k][r['label']][r['round']]=r['ns']; size[k][r['label']]=r['bytes']
for k,m in d.items():
    a,b,c=m['変更前'],m['変更後'],m['変更前2']; ma,mb,mc=(st.median(x.values()) for x in(a,b,c))
    print(f"{k}: {ma:.1f}・{mc:.1f} → {mb:.1f} ({100*(mb/((ma+mc)/2)-1):+.0f}%) 両方より大{sum(b[i]>max(a[i],c[i]) for i in b)} 小{sum(b[i]<min(a[i],c[i]) for i in b)} / {len(b)}  確保 {size[k]['変更前']:.0f} → {size[k]['変更後']:.0f}")
