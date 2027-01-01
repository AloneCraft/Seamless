import gzip,json,os,statistics as st
from collections import defaultdict
d=defaultdict(list);order=[]
for l in gzip.open(os.path.join(os.path.dirname(os.path.abspath(__file__)),'second-run.jsonl.gz'),'rt',encoding='utf-8'):
    j=json.loads(l);k=(j['type'],j['n'],j['name'])
    d[k+(j['mode'],)].append(j['result'])
    if k not in order: order.append(k)
cells=sorted(order,key=lambda k:(k[0],-k[1],['N列','N-1列・隣り合う','N-1列・離れる','半分の列・隣り合う','半分の列・離れる','2列・隣り合う','2列・離れる','1列','0列(同じ値)'].index(k[2])))
M=['memory','single','bulk','scan.old','scan.current']
med=lambda k,m:st.median(x[m] for x in d[k])
noise={m:max(abs(med(c+('変更前2',),m)/med(c+('変更前',),m)-1) for c in cells) for m in M}
print('noise',{m:'%.0f%%'%(100*v) for m,v in noise.items()})
print('n per cell',min(len(v) for v in d.values()),max(len(v) for v in d.values()))
for c in cells:
    o=[]
    for m in M:
        a,b,z=(med(c+(l,),m) for l in('変更前','変更前2','変更後'));q=z/((a+b)/2)-1
        o.append('%.4g→%.4g %+.0f%%%s'%((a+b)/2,z,100*q,'*' if abs(q)>noise[m] else ''))
    r=d[c+('変更後',)][0]
    print(*c,int(r['row']),int(r['kept']),*o,sep='|')
