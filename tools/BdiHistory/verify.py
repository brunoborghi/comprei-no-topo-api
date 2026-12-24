from google.cloud import firestore
from publish import reviewed, verify, PROJECT, FIELDS

if __name__=='__main__':
    digest,report=reviewed()
    verify(firestore.Client(project=PROJECT),digest,report)
    for size in (22,252,1260):
        days=report['calendar'][-size:]
        values=[report['points'][d] for d in days if d in report['points']]
        print('CALENDAR',size,days[0],len(values),
              [sum(v[i] for v in values)/1000 for i in range(len(FIELDS))])
    for year in range(2021,2027):
        values=[v for d,v in report['points'].items() if d.startswith(str(year))]
        print('ANNUAL',year,len(values),[sum(v[i] for v in values)/1000 for i in range(len(FIELDS))])
