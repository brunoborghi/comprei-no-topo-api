"""Do not splice accumulated values across revisions or across missing sessions."""
from collections import defaultdict

FIELDS = ('ForeignMn','InstitutionalMn','IndividualMn','OthersMn')
NAMED = ('investidor estrangeiro','institucionais','investidores individuais')


def edition(key):
    return 'legacy' if key.endswith('/00') else 'revised'


def grouped(row):
    remaining = dict(row['amounts'])
    core = [remaining.pop(k) for k in NAMED]
    return core + [[sum(r[i] for r in remaining.values()) for i in range(2)]]


def net(row):
    return [b-s for b,s in grouped(row)]


def reconcile(calendar, records, end, width=1260):
    days = sorted(d for d in calendar if d <= end)
    if len(days) <= width or days[-1] != end:
        raise ValueError('Calendar does not cover the requested period')
    selected, conflicts, rejected = {}, {}, {}
    by_date = defaultdict(list)
    for key,row in sorted(records.items()):
        if 'ref' in row:
            by_date[row['ref']].append((key, row))
    for day, options in by_date.items():
        # BDI_02 (revised) outranks the contemporary legacy BDI_00.
        rank = max(edition(k) for k,r in options)
        winners = [(k,r) for k,r in options if edition(k)==rank]
        if any(r['amounts'] != winners[0][1]['amounts'] for k,r in winners):
            rejected[day] = 'conflicting bulletins'
            continue
        key,row = winners[-1]
        if any(net(r) != net(row) for k,r in options):
            conflicts[day] = {'chosen':key,'balances':{k:net(r) for k,r in options}}
        selected[day] = (key,row)
    points, gaps = {}, {}
    for i in range(len(days)-width, len(days)):
        day, prev = days[i], days[i-1]
        if day not in selected:
            gaps[day] = rejected.get(day,'missing bulletin')
            continue
        key,now = selected[day]
        value = net(now)
        if day[:7] == prev[:7]:
            if prev not in selected or edition(selected[prev][0]) != edition(key):
                gaps[day] = 'missing or incompatible baseline'
                continue
            base = selected[prev][1]
            if any(a < b for x,y in zip(grouped(now), grouped(base)) for a,b in zip(x,y)):
                gaps[day] = 'decreasing accumulated volume'
                continue
            value = [a-b for a,b in zip(value,net(base))]
        if not any(value) or abs(sum(value)) > 14:
            gaps[day] = 'zero or unbalanced'
            continue
        points[day] = value
    return points, gaps, conflicts, selected
