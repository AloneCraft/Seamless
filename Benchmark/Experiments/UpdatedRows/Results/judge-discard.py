import gzip,json,collections,statistics as st
d=collections.defaultdict(lambda:collections.defaultdict(dict))
for l in gzip.open(__import__('pathlib').Path(__file__).with_name('discard-product.jsonl.gz'),'rt',encoding='utf-8'):
    r=json.loads(l)
    for k,v in r['result'].items():
        if isinstance(v,(int,float)): d[(r['name'],k)][r['mode']][r['round']]=v
        else: d[(r['name'],k)][r['mode']][r['round']]=v
for (n,k),m in d.items():
    a,b,c=m['変更前'],m['変更後'],m['変更前2']
    if not isinstance(a[1],(int,float)): print(n,k,'list',{x:str(m[x][1])[:300] for x in m}); continue
    ma,mb,mc=(st.median(x.values()) for x in(a,b,c))
    w=sum(b[i]>max(a[i],c[i]) for i in a); l=sum(b[i]<min(a[i],c[i]) for i in a)
    base=(ma+mc)/2 or 1
    print(f"{n} | {k} | 前 {ma:.2f} 前2 {mc:.2f} 後 {mb:.2f} | {100*(mb/base-1):+.0f}% (前同士 {100*(mc/ma-1) if ma else 0:+.0f}%) 両方より大{w} 小{l}/{len(a)}")
