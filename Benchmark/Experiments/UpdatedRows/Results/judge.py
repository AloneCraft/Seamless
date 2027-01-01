import json,statistics as st,glob,sys
from collections import defaultdict
import os,gzip,builtins
S=os.path.dirname(os.path.abspath(__file__))+'/'
def open(path): return gzip.open(path+'.gz','rt',encoding='utf-8')
def load(fs,ex):
    d=defaultdict(list)
    for f in fs:
        for l in open(S+f):
            j=json.loads(l); d[(j['shape'],j.get('storage',''),j['change'],j['repeat'],j['mode'])].append(j['result'])
    return d
def noise(d,m):
    r=[]
    for k in d:
        if k[4]=='A': r.append(abs(st.median(x[m] for x in d[k[:4]+("A'",)])/max(st.median(x[m] for x in d[k]),1e-9)-1))
    r.sort(); return r[-1],st.median(r)
db=load([f'db-{s}-{m}.jsonl' for s in('text40','text1000','wide','short') for m in('Memory','Storage')],0)
M=['single.p50','single.commit.p50','single.p99','bulk.stage','bulk.commit','bulk.commit.max','bulk.allocated','memory','kept','scan.old','point.old','scan.current','point.current','bulk.gc']
N={m:noise(db,m) for m in M}
print('揺れ(最大/中央)',{m:'%.0f%%/%.0f%%'%(100*a,100*b) for m,(a,b) in N.items()})
print('形|保存|変更|回数|方式|'+'|'.join(M))
for k in sorted({k[:4] for k in db}):
    base={m:st.median([x[m] for x in db[k+('A',)]]+[x[m] for x in db[k+("A'",)]]) for m in M}
    for mode in ["A","A'",'A+列','B','C1','C2']:
        v=db[k+(mode,)]; o=[]
        for m in M:
            x=st.median(r[m] for r in v); t='%.3g'%x if x<1000 else '%.0f'%x
            if mode not in("A","A'") and base[m]>0:
                q=x/base[m]-1; t+='(%+.0f%%%s)'%(100*q,'*' if abs(q)>N[m][0] else '')
            o.append(t)
        print(*k,mode,len(v),*o,sep='|')
