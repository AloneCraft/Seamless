import collections,gzip,json,pathlib,statistics as st
# 慣らしの回を除き、プロセスごとの中央値を取り、さらに全プロセスの中央値を比べる
for file,warm in(('reclaim.jsonl.gz',2),('append.jsonl.gz',3)):
    print('##',file); d=collections.defaultdict(lambda:collections.defaultdict(lambda:collections.defaultdict(list)))
    for line in gzip.open(pathlib.Path(__file__).with_name(file),'rt',encoding='utf-8'):
        r=json.loads(line)
        if r['at']>=warm: d[(r.get('name',r.get('kind')),r['size'])][r['label']][r['round']].append(r['ns'])
    for k,m in d.items():
        a,b,c=({i:st.median(v) for i,v in m[x].items()} for x in('変更前','変更後','変更前2'))
        ma,mb,mc=(st.median(x.values()) for x in(a,b,c))
        print(f"{k[0]} {k[1]}: {ma:.1f}・{mc:.1f} → {mb:.1f} ({100*(mb/((ma+mc)/2)-1):+.0f}%) 両方より大{sum(b[i]>max(a[i],c[i]) for i in b)} 小{sum(b[i]<min(a[i],c[i]) for i in b)} / {len(b)}")
