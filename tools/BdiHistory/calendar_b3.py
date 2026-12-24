"""The COTAHIST dates are an independent trading calendar, never a source of flows."""
import io
import zipfile
import requests
from collections import Counter
from datetime import datetime
from cache import write,read
from archive import USER_AGENT

def load_year(year):
    name = 'calendar/' + str(year)
    saved = read(name, {})
    if saved:
        return saved
    url = f'https://bvmf.bmfbovespa.com.br/InstDados/SerHist/COTAHIST_A{year}.ZIP'
    result = requests.get(url, timeout=(15,120),headers={'User-Agent':USER_AGENT})
    result.raise_for_status()
    days = Counter()
    with zipfile.ZipFile(io.BytesIO(result.content)) as z:
        entries = [n for n in z.namelist() if n.upper().endswith('.TXT')]
        if len(entries) != 1:
            raise ValueError('unexpected zip layout')
        with z.open(entries[0]) as file:
            for line in file:
                if line[:2] == b'01' and line[24:27] == b'010':
                    days[line[2:10].decode()] += 1
    dates = {datetime.strptime(d,'%Y%m%d').date().isoformat(): count for d,count in days.items()}
    if not dates or any(not d.startswith(str(year)) for d in dates):
        raise ValueError('invalid trading calendar')
    write(name, dates)
    return dates

if __name__ == '__main__':
    for year in range(2021,2027):
        try:
            rows = load_year(year)
            print(year,len(rows),min(rows),max(rows),min(rows.values()))
        except Exception as ex:
            print(year, str(ex)[:200])
