from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from datetime import date,timedelta
from itertools import groupby
import time

from archive import extract, download
from cache import read, write


def dates():
    day = date(2021, 10, 25)
    while day <= date(2026,12,23):
        if day.weekday() < 5:
            yield day.isoformat()
        day += timedelta(days=1)


def tasks(d):
    if d <= '2022-04-01':
        yield d, '00'
    if d >= '2022-03-01':
        yield d, '02'


def collect(repair=False):
    calendar = {d for y in range(2021,2027) for d in read('calendar/'+str(y))}
    # Network requests can overlap. PDFium must only run in the main thread.
    with ThreadPoolExecutor(3) as pool:
        for month, group in groupby(dates(), lambda d: d[:7]):
            name = 'months/' + month
            cache = read(name, {})
            if repair and not cache:
                break
            if cache and not repair:
                continue
            missing = [key for d in group if d in calendar for key in tasks(d)
                       if 'ref' not in cache.get('/'.join(key), {})
                       and (not repair or cache.get('/'.join(key), {}).get('error') in ('duplicate row','layout','oversize'))]
            if not missing:
                continue
            for start in range(0,len(missing),6):
                batch = missing[start:start+6]
                before = time.monotonic()
                for key, raw in zip(batch,pool.map(download,batch)):
                    try:
                        item = {'error':raw} if isinstance(raw,str) else extract(raw,*key)
                    except Exception as ex:
                        item = {'error':type(ex).__name__}
                    cache['/'.join(key)] = item
                time.sleep(max(0, len(batch)*0.32 - (time.monotonic()-before)))
            write(name,cache)
            stats = Counter(row.get('error','ok') for row in cache.values())
            print(month,dict(stats))
            if stats['HTTP403'] > 10 or stats['HTTP429'] > 2 or stats['layout'] > 14 or stats['duplicate row'] > 14:
                raise RuntimeError('Review ' + month + ' before continuing')


if __name__ == '__main__':
    collect()
