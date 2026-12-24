import unittest

from archive import parse
from publish import merge,missing
from reconcile import reconcile,net

SAMPLE = """Dados acumulados do início do mês até o dia 29/03/2022
Compras (R$) Mil Vendas (R$) Mil
Institucionais 157,854,765 12.01 173,621,365 13.21
Instituições Financeiras 23,025,622 1.75 23,491,199 1.79
Investidor Estrangeiro 369,612,938 28.12 350,655,947 26.68
Investidores Individuais 98,535,814 7.50 104,240,827 7.93
Outros 8,083,194 0.62 5,102,994 0.39"""


def row(day,x):
    return {'ref':day,'amounts':{'investidor estrangeiro':[x*2,x],
            'institucionais':[x,x*2],'investidores individuais':[x,x],'outros':[x,x]}}


class TestHistory(unittest.TestCase):
    days=['2022-02-25','2022-03-02','2022-03-03','2022-03-04']

    def test_table(self):
        text=SAMPLE+'\nParticipação dos investidores mensal\n'+SAMPLE
        self.assertEqual(net(parse(text,'2022-03-31')),[18956991,-15766600,-5705013,2514623])
        localized=SAMPLE.translate(str.maketrans('.,',',.'))
        self.assertEqual(parse(localized,'2022-03-31'),parse(SAMPLE,'2022-03-31'))
        for invalid in [SAMPLE.replace('13.21',''),SAMPLE.replace('8,083','8,103')]:
            with self.assertRaises(ValueError):
                parse(invalid,'2022-03-31')

    def test_no_splicing_at_change(self):
        a,b,c=self.days[1:]
        records={'1/00':row(a,90),'2/00':row(b,92),'2/02':row(b,50),'3/02':row(c,55)}
        points,gaps,conflicts,_=reconcile(self.days,records,c,3)
        self.assertEqual(points[a][0],90)
        self.assertIn(b,gaps)
        self.assertEqual(conflicts[b]['chosen'],'2/02')
        self.assertEqual(points[c][0],5)

    def test_missing_and_conflicts(self):
        a,b,c=self.days[1:]
        records={'1/02':row(a,5),'3/full':row(c,10)}
        self.assertEqual(set(reconcile(self.days,records,c,3)[0]),{a})
        records['2/02']=row(b,6)
        self.assertEqual(reconcile(self.days,records,c,3)[0][c][0],4)
        records['4/02']=row(b,9)
        self.assertEqual(set(reconcile(self.days,records,c,3)[0]),{a})

    def test_merge_is_guarded_and_repeatable(self):
        v={'2026-12-21':[-407964,172497,-17909,253376]}
        rows=merge([],v)
        self.assertEqual(rows,merge(rows,v))
        with self.assertRaises(ValueError):
            merge(rows,{'2026-12-21':[0,1,0,-1]})
        with self.assertRaises(ValueError):
            merge(rows+rows,v)

    def test_calendar_keeps_unknown_dates_and_removes_filled_gaps(self):
        current={'MissingSessions':self.days[:2]}
        rows=[{'Date':self.days[1]}]
        report={'gaps':dict.fromkeys(self.days[1:3])}
        self.assertEqual(missing(current,rows,report),[self.days[0],self.days[2]])
