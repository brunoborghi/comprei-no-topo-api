"""Look up rejected chapters in the complete electronic BDI (not the legacy BDI)."""
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from time import sleep
from archive import extract,download
from cache import read,write
from collect import dates


def run():
    calendar = {d for y in range(2021,2027) for d in read('calendar/'+str(y))}
    with ThreadPoolExecutor(2) as pool:
        for mo in sorted({d[:7] for d in dates()}):
            data=read('months/'+mo,{})
            if not data:
                break
            cache=read('full/'+mo,{})
            pending=[(k[:10],'full') for k,row in data.items()
                     if k[:10] in calendar and 'error' in row
                     and (k[:10] not in cache or cache[k[:10]].get('error') in ('layout','oversize'))]
            if not pending:
                continue
            for start in range(0,len(pending),4):
                batch=pending[start:start+4]
                for (d,chapter),raw in zip(batch,pool.map(download,batch)):
                    try:
                        result={'error':raw} if isinstance(raw,str) else extract(raw,d,chapter)
                    except Exception as ex:
                        result={'error':type(ex).__name__}
                    cache[d]=result
                sleep(0.6)
            write('full/'+mo,cache)
            stats=Counter(r.get('error','ok') for r in cache.values())
            print(mo,dict(stats))
            if stats['HTTP403'] or stats['HTTP429']:
                raise RuntimeError('Check source availability')

if __name__=='__main__':
    run()
