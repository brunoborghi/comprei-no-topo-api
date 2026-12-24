"""Publish exactly the reviewed report. No broad collection scans or overwrites."""
import os
import re
from collections import Counter
from datetime import datetime,timezone

from google.cloud import firestore
from audit import END,PROJECT,TARGET,fingerprint
from cache import read
from reconcile import FIELDS


def reviewed():
    digest = os.environ.get('APPROVED_REPORT','')
    if not re.fullmatch('[a-f0-9]{64}',digest):
        raise ValueError('Supply the specific reviewed audit fingerprint')
    report = read('audits/'+digest)
    if fingerprint(report)!=digest:
        raise ValueError('Report changed')
    points, days = report['points'], report['calendar']
    if (len(set(days))!=1260 or days!=sorted(days) or set(points) | set(report['gaps']) != set(days)
            or set(points) & set(report['gaps']) or days[-1]!=END or END not in points
            or report['overlap']!=report['existing'] or report['existing']<19
            or report['checkedMonths']<35 or len(points)<1000):
        raise ValueError('Incomplete audit or Firestore mismatch')
    for d,values in points.items():
        if (report['selected'][d] not in report['evidence'] or len(values)!=4
                or any(type(x)!=int for x in values) or abs(sum(values))>14):
            raise ValueError('Invalid point '+d)
    return digest,report


def merge(existing,points):
    rows = {r['Date']:r for r in existing}
    if len(rows)!=len(existing):
        raise ValueError('Duplicate input history')
    for day,values in points.items():
        if day in rows:
            old=rows[day]
            if old['Source']!='b3_bdi' or any(old[k]!=v/1000 for k,v in zip(FIELDS,values)):
                raise ValueError('Changed Firestore balance '+day)
        else:
            rows[day]={'Date':day,'Source':'b3_bdi',**{k:v/1000 for k,v in zip(FIELDS,values)}}
    if len(rows)>2520:
        raise ValueError('Would truncate existing history')
    return [rows[d] for d in sorted(rows)]


def summary(rows):
    print('READBACK',len(rows),rows[0]['Date'],rows[-1]['Date'])
    for count in (22,252,1260):
        window=rows[-count:]
        print('RANGE',count,len(window),*[round(sum(r[k] for r in window),3) for k in FIELDS])
    print('YEARS',dict(Counter(r['Date'][:4] for r in rows)))


def missing(current,rows,report):
    recorded=set(current.get('MissingSessions',[])) | set(report['gaps'])
    return sorted(recorded - {r['Date'] for r in rows})


def run(coverage_only=False):
    digest,report=reviewed()
    db=firestore.Client(project=PROJECT)
    daily=db.document(TARGET)
    run_doc=daily.collection('imports').document(digest)

    @firestore.transactional
    def commit(tx):
        current=daily.get(transaction=tx).to_dict()
        prior=run_doc.get(transaction=tx)
        merged=merge(current['Sessions'],report['points'])
        gaps=missing(current,merged,report)
        if prior.exists:
            if merged!=current['Sessions'] or prior.get('Gaps')!=report['gaps']:
                raise ValueError('Previous run no longer matches')
            if coverage_only and current.get('MissingSessions')!=gaps:
                tx.update(daily,{'MissingSessions':gaps})
            return
        if coverage_only:
            raise ValueError('Missing original import')
        if len(current['Sessions'])!=report['existing'] or current['Retained']:
            raise ValueError('Re-run audit on fresh Firestore history')
        if len(merged)==len(current['Sessions']):
            raise ValueError('No changes to publish')
        # Retain the original snapshot and all source decisions atomically.
        tx.create(run_doc,{'CreatedAt':firestore.SERVER_TIMESTAMP,'Previous':current,
                   'Audit':os.environ['BDI_ROOT']+'/audits/'+digest+'.json',
                   'Start':report['calendar'][0],'End':END,
                   'Gaps':report['gaps'],'Conflicts':report['conflicts'],
                   'Added':len(merged)-len(current['Sessions'])})
        tx.update(daily,{'Sessions':merged,'MissingSessions':gaps,
                         'UpdatedAt':datetime.now(timezone.utc).isoformat()})

    commit(db.transaction())
    verify(db,digest,report)


def verify(db,digest,report):
    daily=db.document(TARGET)
    run=daily.collection('imports').document(digest).get().to_dict()
    data=daily.get().to_dict()
    if data['Sessions']!=merge(run['Previous']['Sessions'],report['points']):
        raise ValueError('Readback mismatch')
    if data.get('MissingSessions')!=missing(run['Previous'],data['Sessions'],report):
        raise ValueError('Calendar readback mismatch')
    print('CALENDAR GAPS',len(data['MissingSessions']))
    print('VERIFIED',digest,'added',run['Added'],'retained',data['Retained'])
    summary(data['Sessions'])


if __name__=='__main__':
    run()
