# One table from the csv files of a run; more than 20 % worse comes first.
import csv,glob,os,sys
from collections import defaultdict
out=sys.argv[1]; d=defaultdict(dict); err=[]
for f in sorted(glob.glob(out+'/*.csv')):
    tag=os.path.basename(f)[:-4]
    for r in csv.DictReader(open(f,encoding='utf-8-sig')):
        if 'View' in r:
            k=f"{tag}: {r['View']} {r['Shape']}"; side='old' if r['Db'].endswith('Old') else 'new'
            if r['Error']: err.append((k,side,r['Error'])); continue
            v=dict(pages=r['Reads'],cpu=r['CpuMs'],ms=r['Ms'],compile_cpu=r['CompileCpuMs'],compile_kb=r['CompileMemKB'],asked_kb=r['AskedKB'])
        else:
            k=f"{tag}: {r['Op']}"; side=r['Side']
            if int(r['Http'])>=400: err.append((k,side,'http '+r['Http'])); continue
            v=dict(statements=r['Statements'],pages=r['Pages'],cpu=r['CpuMs'],ms=r['Ms'])
        v={a:float(b or 0) for a,b in v.items()}; p=d[k].get(side)
        d[k][side]={a:min(b,p[a]) for a,b in v.items()} if p else v   # the better of the rounds
floor=dict(pages=100,cpu=20,ms=50,compile_cpu=100,compile_kb=5000,asked_kb=5000,statements=5)
rows=[]
for k,x in d.items():
    if len(x)<2: err.append((k,'','only one side')); continue
    bad=[m for m in x['old'] if x['new'][m]>1.2*x['old'][m] and x['new'][m]-x['old'][m]>floor[m]]
    rows.append((not bad,k,x,bad))
print('| What | Worse by more than 20 % | '+'Old / new |\n|---|---|---|')
for _,k,x,bad in sorted(rows,key=lambda r:(r[0],r[1])):
    print(f"| {k} | {', '.join(bad) or '-'} | "+'; '.join(f"{m} {x['old'][m]:,.0f} / {x['new'][m]:,.0f}" for m in x['old'])+' |')
for e in err: print('NOT MEASURED:',*e)
