import collections,gzip,json,pathlib,statistics as st
d=collections.defaultdict(lambda:collections.defaultdict(lambda:collections.defaultdict(list)))
for l in gzip.open(pathlib.Path(__file__).with_name('single.jsonl.gz'),'rt',encoding='utf-8'):
    r=json.loads(l)
    if r['at']>=5: d[('メモリ ' if r['memory'] else 'ファイル ')+r['name']][r['label']][r['round']].append(r['ns'])
for k,m in sorted(d.items()):
    a,b,c=({i:st.median(v) for i,v in m[x].items()} for x in('変更前','変更後','変更前2')); ma,mb,mc=(st.median(x.values()) for x in(a,b,c))
    print(f"{k}: {ma:.1f}・{mc:.1f} → {mb:.1f} ({100*(mb/((ma+mc)/2)-1):+.0f}%) 大{sum(b[i]>max(a[i],c[i]) for i in b)} 小{sum(b[i]<min(a[i],c[i]) for i in b)} / {len(b)}")
