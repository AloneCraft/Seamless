import json,statistics as st,os
from collections import defaultdict
p=os.path.join(os.path.dirname(os.path.abspath(__file__)),'final.jsonl')
if os.path.exists(p): f=open(p,encoding='utf-8')
else:
    import gzip; f=gzip.open(p+'.gz','rt',encoding='utf-8')
d=defaultdict(list)
for l in f:
    j=json.loads(l); d[(j['shape'],j['change'],j['repeat'],j['mode'])].append(j['result'])
M=['single.commit.p50','single.p99','bulk.commit','bulk.allocated','memory','scan.old','point.old','scan.current','point.current']
med=lambda k,m:st.median(x[m] for x in d[k])
cells=sorted({k[:3] for k in d})
noise={m:max(abs(med(c+('変更前2',),m)/med(c+('変更前',),m)-1) for c in cells) for m in M}
print('揺れの最大',{m:'%.0f%%'%(100*v) for m,v in noise.items()})
print('|条件|'+'|'.join(M)+'|')
for c in cells:
    o=[]
    for m in M:
        a,b,z=(med(c+(l,),m) for l in('変更前','変更前2','変更後')); q=z/((a+b)/2)-1
        o.append('%.4g/%.4g→%.4g %+.0f%%%s'%(a,b,z,100*q,'*' if abs(q)>noise[m] else ''))
    print('|',*c,len(d[c+('変更後',)]),'|','|'.join(o),'|')
