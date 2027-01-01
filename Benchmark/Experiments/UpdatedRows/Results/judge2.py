import json,statistics as st
from collections import defaultdict
import os,gzip,builtins
S=os.path.dirname(os.path.abspath(__file__))+'/'
def open(path): return gzip.open(path+'.gz','rt',encoding='utf-8')
def load(fs):
    d=defaultdict(list)
    for f in fs:
        for l in open(S+f):
            j=json.loads(l); d[(j['shape'],j.get('storage','')+str(j.get('least','')),j['change'],j['repeat'],j['mode'])].append(j['result'])
    return d
def med(v,m): return st.median(x[m] for x in v)
def rep(name,d,M):
    N={}
    print('##',name)
    for m in M:
        r=[abs(med(d[k[:4]+("A'",)],m)/med(d[k],m)-1) for k in d if k[4]=='A' and med(d[k],m)>0]
        N[m]=max(r); print(m,'A/A\' max %.0f%% median %.0f%%'%(100*max(r),100*st.median(r)))
    for mode in ['A+列','B','C1','C2']:
        for m in M:
            allr=[];red=[];out=[]
            for k in d:
                if k[4]!=mode: continue
                b=(med(d[k[:4]+('A',)],m)+med(d[k[:4]+("A'",)],m))/2
                if b<=0: continue
                q=med(d[k],m)/b-1
                small=med(d[k],'kept')<0.7*med(d[k[:4]+('A',)],'kept')
                (red if small else allr).append(q)
                if abs(q)>N[m]: out.append((round(100*q),)+k[:4])
            f=lambda a:'n=%d med %+.1f%% [%+.0f..%+.0f]'%(len(a),100*st.median(a),100*min(a),100*max(a)) if a else '-'
            print(mode,m,'減った条件',f(red),'| 減らない条件',f(allr),'| 揺れ超 悪化',sorted([o for o in out if o[0]>0],reverse=True)[:7],'改善数',sum(o[0]<0 for o in out))
rep('store',load([f'store-{s}-64.jsonl' for s in('text40','text1000','short','wide','widefixed')]+['store-text40-16.jsonl','store-short-16.jsonl']),['update.p50','update.p99','update.mean','allocated','memory','scan.old','point.old','scan.current','point.current'])
db=load([f'db-{s}-{m}.jsonl' for s in('text40','text1000','wide','short') for m in('Memory','Storage')])
rep('db',db,['single.p50','single.p99','bulk.stage','bulk.commit','scan.old','point.old','scan.current','point.current'])
print('keptのばらつき')
for k,v in sorted(db.items()):
    x=[round(r['kept'],1) for r in v]
    if max(x)-min(x)>1: print(k,x)
