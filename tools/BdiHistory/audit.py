from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import json
from google.cloud import firestore
from cache import read,write
from collect import dates
from reconcile import reconcile,FIELDS,net
from report import ledger

END = '2026-12-21'
TARGET = 'market/shared/investorFlow/daily'
PROJECT = 'comprei-no-topo-api'


def load():
    months = sorted({d[:7] for d in dates()})
    calendar = sorted(d for y in range(2021,2027) for d in read('calendar/'+str(y)))
    records = {}
    def fetch(mo):
        chapters = read('months/'+mo,{})
        for d, row in read('full/'+mo,{}).items():
            if 'ref' in row:
                chapters[d+'/full'] = row
        return chapters
    with ThreadPoolExecutor(8) as workers:
        for rows in workers.map(fetch,months):
            records.update(rows)
    records.update(read('other',{}))
    return calendar,records


def fingerprint(report):
    return sha256(json.dumps(report,sort_keys=True).encode()).hexdigest()

def audit():
    calendar,records = load()
    expected = [d for d in calendar if d<=END][-1260:]
    points,gaps,conflicts,selected = reconcile(calendar,records,END)
    # Check the telescoping sum independently for each month starting
    # on its first session. Never carry a missing day into another month.
    checked = 0
    for month in sorted({d[:7] for d in expected})[1:]:
        window = [d for d in expected if d.startswith(month)]
        if any(d in gaps for d in window):
            continue
        totals = [sum(points[d][i] for d in window) for i in range(4)]
        if totals != net(selected[window[-1]][1]):
            raise ValueError('Invalid monthly sum: '+month)
        checked += 1
    print('MATCHED MONTHS',checked)
    print('START',expected[0],END,'valid',len(points),'gaps',len(gaps))
    print('OVERLAP',len(conflicts),conflicts.get('2022-03-29'))
    for year in range(2021,2027):
        dates_y=[d for d in expected if d.startswith(str(year))]
        missing=[d for d in dates_y if d in gaps]
        print('YEAR',year,len(dates_y)-len(missing),len(dates_y),
              dict(Counter(gaps[d] for d in missing)),
              ' '.join(d[5:] for d in missing[:40]))
    errors=Counter(row['error'] for k,row in records.items()
                   if 'error' in row and k[:10] in calendar and k[:10]+'/full' not in records)
    print('UNRESOLVED',dict(errors))
    db=firestore.Client(project=PROJECT)
    old=db.document(TARGET).get().to_dict()['Sessions']
    overlap=0
    for r in old:
        if r['Date'] in points:
            if [round(r[k]*1000) for k in FIELDS]!=points[r['Date']]:
                raise ValueError('Firestore mismatch: '+r['Date'])
            overlap+=1
    print('FIRESTORE',len(old),'equal',overlap)
    report={'calendar':expected,'points':points,'gaps':gaps,'conflicts':conflicts,
            'selected':{d:key for d,(key,row) in selected.items()},
            'evidence':{key:[row['page'],row['sha256']] for key,row in records.items() if 'ref' in row},
            'errors':{k:v['error'] for k,v in records.items() if 'error' in v},
            'overlap':overlap,'existing':len(old),'checkedMonths':checked}
    digest=fingerprint(report)
    write('audits/'+digest,report)
    ledger(report,digest)
    print('REPORT',digest)
    return report

if __name__=='__main__':
    audit()
