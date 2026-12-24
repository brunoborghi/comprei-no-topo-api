"""Read only the authorized BDI archives; retain evidence in integer BRL thousands."""
import hashlib
import re
import threading
import time
import unicodedata
from datetime import date, datetime

import pypdfium2 as pdf
import requests

PROFILES = ('institucionais', 'instituicoes financeiras', 'investidor estrangeiro',
            'investidores individuais', 'outros', 'clubes de investimento',
            'empresas publicas e privadas')
MARK = re.compile(r'dados acumulados (?:do inicio do mes ate o dia |entre:?\s*\d\d/\d\d/\d{4}\s+e\s+)(\d\d/\d\d/\d{4})')
NUMBER = r'(\d{1,3}(?:[.,]\d{3})+|\d+)'
ROW = re.compile('(' + '|'.join(PROFILES) + r')\s+' + NUMBER +
                 r'\s+\d+[,.]\d+%?\s+' + NUMBER + r'\s+\d+[,.]\d+%?')
USER_AGENT = 'CompreiNoTopo/1.0'
local = threading.local()


def parse(text, issue):
    flat = ' '.join(unicodedata.normalize('NFKD', text).encode('ascii','ignore')
                    .decode().lower().split())
    # Only the buy/sell table. The following monthly table adds purchases and
    # sales, and some old bulletins append a second table dated YYYYMMDD.
    flat = re.split(r'participacao dos investidores mensal|dados acumulados entre:?\s*\d{8}\b', flat)[0]
    match = MARK.search(flat)
    if not match or 'compras' not in flat or 'vendas' not in flat:
        raise ValueError('layout')
    day = datetime.strptime(match[1], '%d/%m/%Y').date()
    if not 1 <= (date.fromisoformat(issue) - day).days <= 16:
        raise ValueError('date')
    amounts = {}
    for name, buy, sell in ROW.findall(flat):
        if name in amounts:
            raise ValueError('duplicate row')
        amounts[name] = [int(re.sub('[.,]', '', n)) for n in (buy, sell)]
    if set(amounts) not in (set(PROFILES[:5]), set(PROFILES)):
        raise ValueError('profiles:' + str(len(amounts)))
    if max(max(x) for x in amounts.values()) > 10**10 or sum(x[0] for x in amounts.values()) == 0:
        raise ValueError('scale')
    residue = sum(b - s for b, s in amounts.values())
    if abs(residue) > len(amounts):
        raise ValueError('balance:' + str(residue))
    return {'ref': day.isoformat(), 'amounts': amounts}


def extract(raw, issue, chapter):
    doc = pdf.PdfDocument(raw)
    try:
        # The section moved several times. Always validate the heading and numbers.
        hints = ([15, 16, 14] if chapter == '00' else
                 [12, 13, 14, 15, 16, 10, 11] if chapter == 'full' else
                 [0, 5, 6, 4, 7] if issue < '2025' else [42, 45, 46, 43, 44, 0, 5])
        error = 'missing'
        for i in dict.fromkeys(hints + list(range(min(len(doc), 100)))):
            if i >= len(doc):
                continue
            page = doc[i]
            try:
                tp = page.get_textpage()
                try:
                    t = tp.get_text_bounded()
                finally:
                    tp.close()
            finally:
                page.close()
            if 'estrangeiro' not in t.lower() or 'institucionais' not in t.lower():
                continue
            try:
                return dict(parse(t, issue), page=i + 1, sha256=hashlib.sha256(raw).hexdigest())
            except ValueError as ex:
                error = str(ex)
                if 'dados acumulados' in t.lower() and 'vendas (r$)' in t.lower():
                    break
        return {'error':error}
    finally:
        doc.close()


def url(issue, chapter):
    prefix = ('https://bvmf.bmfbovespa.com.br/download/BOLETINSDIARIOS/' if chapter == '00'
              else 'https://arquivos.b3.com.br/bdi/download/bdi/' + issue + '/')
    return prefix + 'BDI_' + ('00' if chapter == 'full' else chapter) + '_' + issue.replace('-', '') + '.pdf'


def download(key):
    issue, chapter = key
    if not hasattr(local, 'session'):
        local.session = requests.Session()
        local.session.headers.update({'User-Agent':USER_AGENT})
    for attempt in range(3):
        try:
            with local.session.get(url(issue, chapter), timeout=(8, 40), stream=True) as r:
                if r.status_code == 200:
                    raw = bytearray()
                    for part in r.iter_content(131072):
                        raw.extend(part)
                        if len(raw) > 128_000_000:
                            return 'oversize'
                    return bytes(raw) if raw.startswith(b'%PDF') else 'content'
                error = 'HTTP' + str(r.status_code)
                if r.status_code not in (429, 502, 503, 504):
                    return error
        except requests.RequestException as ex:
            error = type(ex).__name__
        time.sleep(3 * (attempt + 1))
    return error
