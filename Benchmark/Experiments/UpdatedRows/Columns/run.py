"""変更前の作業ツリーと変更後の作業ツリーで組み立てた物を、順番を入れ替えて7回ずつ流す。
使い方: python3 run.py <変更前のツリー> <変更後のツリー> <空のデータの場所> <結果のファイル>"""
import subprocess,random,sys
before,after,data,result=sys.argv[1:]
ex=lambda tree:f'{tree}/Benchmark/Experiments/bin/UpdatedRows/Release/net10.0/UpdatedRows.dll'
r=random.Random(11)
with open(result,'w',encoding='utf-8') as out:
    for number in range(1,8):
        jobs=[(kind,label) for kind in('L','S') for label in('変更前','変更前2','変更後')]
        r.shuffle(jobs)
        for kind,label in jobs:
            p=subprocess.run(['dotnet',ex(after if label=='変更後' else before),label,data,kind,str(number)],capture_output=True,text=True,timeout=900)
            out.write(p.stdout)
            out.flush()
            if p.returncode:
                print(kind,label,number,p.stderr[:600],flush=True)
        print('done',number,flush=True)
