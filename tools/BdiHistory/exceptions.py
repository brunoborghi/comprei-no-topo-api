from audit import load,END
from reconcile import reconcile,net
from archive import download,extract,pdf
from cache import write
from datetime import date,timedelta

calendar,records=load()
days=sorted(d for d in calendar if d<=END)[-1260:]
points,gaps,conflicts,selected=reconcile(calendar,records,END)
for day in gaps:
    if day[:7] in ('2023-04','2023-05','2023-06','2023-07','2023-08','2023-09','2023-10','2023-11'):
        continue
    i=calendar.index(day)
    issue=calendar[i+2]
    print('gap',day,gaps[day],issue,[(k, r.get('ref',r.get('error'))) for k,r in records.items() if k.startswith(issue) or r.get('ref')==day])
for d in ['2025-02-11','2023-04-03','2023-10-02','2023-10-03','2024-01-02','2024-01-03','2026-04-22','2026-04-23']:
    raw=download((d,'02'))
    if isinstance(raw,str):
        continue
    doc=pdf.PdfDocument(raw)
    for i in range(len(doc)):
        p=doc[i]
        tp=p.get_textpage()
        t=' '.join(tp.get_text_bounded().lower().split())
        tp.close()
        p.close()
        if 'institucionais' in t or 'acumulados do in' in t:
            a=max(0,t.find('institucionais')-195)
            print('table',d,i+1,t[a:a+440])
    doc.close()
other={}
for d in ('2025-12-24','2025-12-31','2026-04-21','2026-10-12','2021-12-31','2021-12-24'):
    kind='00' if d<'2022' else '02'
    raw=download((d,kind))
    if isinstance(raw,str):
        print('extra',d,raw)
        continue
    row=extract(raw,d,kind)
    if 'ref' in row and row['ref'] in gaps:
        other[d+'/'+kind]=row
    print('extra',d,row.get('ref',row.get('error')))
write('other',other)
