"""Reproducible reconciliation ledger. Blank amounts denote an unresolved date."""
import csv
from io import StringIO
from archive import url
from cache import blob

REASON = {
    'missing bulletin':'Sem acumulado válido no PDF',
    'conflicting bulletins':'Publicações divergentes da mesma versão',
    'missing or incompatible baseline':'Base anterior ausente ou metodologia diferente',
    'decreasing accumulated volume':'Volume acumulado decrescente',
    'zero or unbalanced':'Sem movimento verificável ou saldo inconsistente',
}


def ledger(report,digest):
    buffer=StringIO()
    out=csv.writer(buffer,delimiter=';')
    out.writerow(['Pregão','Situação','Estrangeiro (R$ mil)','Institucional (R$ mil)',
                  'Individual (R$ mil)','Demais (R$ mil)','Edição','Página PDF','Boletim',
                  'PDF de referência','PDF da base anterior','Acumulado estrangeiro legado (R$ mil)',
                  'Acumulado estrangeiro revisado (R$ mil)'])
    prev=None
    for day in report['calendar']:
        key=report['selected'].get(day)
        values=report['points'].get(day)
        status=REASON[report['gaps'][day]] if not values else 'Validado'
        issue,page,edition,link,base='','','','',''
        if key:
            issue,ch=key.split('/')
            link=url(issue,ch)
            page=report['evidence'][key][0]
            edition={'00':'Antigo','02':'Capítulo','full':'Completo'}[ch]
            if ch=='00' and values:
                status='Boletim original anterior à revisão'
        if values and prev and day[:7]==prev[:7]:
            base=url(*report['selected'][prev].split('/'))
        comparison=report['conflicts'].get(day)
        old,new='',''
        if comparison:
            old=next(x[0] for k,x in comparison['balances'].items() if k.endswith('/00'))
            new=comparison['balances'][comparison['chosen']][0]
        out.writerow([day,status,*(values or ['']*4),issue,page,edition,link,base,old,new])
        prev=day
    target=blob('audits/'+digest)
    csv_blob=target.bucket.blob(target.name[:-5]+'.csv')
    csv_blob.upload_from_string(buffer.getvalue().encode('utf-8-sig'),content_type='text/csv')
