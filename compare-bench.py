# -*- coding: utf-8 -*-
import openpyxl, sys, io, os

sys.stdout.reconfigure(encoding='utf-8')

BASE = r'D:\CDSS_Google\artifacts\bench-BASELINE.xlsx'
FINAL = r'D:\CDSS_Google\artifacts\bench-FINAL.xlsx'
SHEET = '\u5168\u91cf\u5339\u914d\u5bf9\u7167\u660e\u7ec6'

def load(path):
    wb = openpyxl.load_workbook(path, read_only=True, data_only=True)
    ws = wb[SHEET]
    rows = ws.iter_rows(values_only=True)
    hdr = None
    for r in rows:
        if r and r[0] == '\u884c\u53f7':
            hdr = list(r); break
    idx = {name: i for i, name in enumerate(hdr)}
    data = {}
    for r in rows:
        if r is None or r[0] is None: continue
        data[r[0]] = {
            'name': r[idx['\u539f\u59cb\u8bca\u65ad\u540d\u79f0']],
            'subcat': r[idx['Top1\u63a8\u8350\u4e9a\u76ee']],
            'subcatTop1': r[idx['\u4e9a\u76eeTop1\u4e00\u81f4']],
            'subcatTopN': r[idx['\u4e9a\u76eeTopN\u547d\u4e2d']],
            'clinTop1': r[idx['\u56fd\u4e34Top1\u4e00\u81f4']],
            'clinTopN': r[idx['\u56fd\u4e34TopN\u547d\u4e2d']],
            'clinCode': r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u7f16\u7801']],
            'clinName': r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u540d\u79f0']],
            'status': r[idx['Top1\u88c1\u51b3\u72b6\u6001']],
        }
    wb.close()
    return data

base = load(BASE); fin = load(FINAL)
print(f'baseline rows: {len(base)}   final rows: {len(fin)}')

def truthy(v):
    if v is None: return False
    if isinstance(v, bool): return v
    s = str(v).strip().lower()
    return s in ('true', '1', 'yes', '\u662f', 'y')

improved, regressed, changed = [], [], []
for k in sorted(set(base) & set(fin)):
    b, f = base[k], fin[k]
    sb = sum(truthy(b[x]) for x in ('subcatTop1','subcatTopN','clinTop1','clinTopN'))
    sf = sum(truthy(f[x]) for x in ('subcatTop1','subcatTopN','clinTop1','clinTopN'))
    if sf > sb: improved.append((k,b,f,sb,sf))
    elif sf < sb: regressed.append((k,b,f,sb,sf))
    elif b['subcat'] != f['subcat'] or b['clinCode'] != f['clinCode'] or b['status'] != f['status']:
        changed.append((k,b,f))

print('\n===== \u6539\u5584 =====')
for k,b,f,sb,sf in improved:
    print(f'  \u884c{k} \u300c{b["name"]}\u300d: {sb} -> {sf}')
    print(f'      \u4e9a\u76ee {b["subcat"]} -> {f["subcat"]} | \u7801 {b["clinCode"]}({b["clinName"]}) -> {f["clinCode"]}({f["clinName"]})')
    print(f'      \u88c1\u51b3 {b["status"]} -> {f["status"]}')

print('\n===== \u9000\u5316 =====')
if not regressed: print('  (\u65e0)')
for k,b,f,sb,sf in regressed:
    print(f'  \u884c{k} \u300c{b["name"]}\u300d: {sb} -> {sf}')
    print(f'      \u4e9a\u76ee {b["subcat"]} -> {f["subcat"]} | \u7801 {b["clinCode"]}({b["clinName"]}) -> {f["clinCode"]}({f["clinName"]})')
    print(f'      \u88c1\u51b3 {b["status"]} -> {f["status"]}')

print('\n===== \u540c\u5206\u4f46\u7ed3\u8bba\u53d8\u5316 =====')
print(f'  \u5171 {len(changed)} \u6761')
for k,b,f in changed[:50]:
    print(f'  \u884c{k} \u300c{b["name"]}\u300d: \u4e9a\u76ee {b["subcat"]} -> {f["subcat"]} | \u7801 {b["clinCode"]} -> {f["clinCode"]} | \u88c1\u51b3 {b["status"]} -> {f["status"]}')

print(f'\n===== \u6c47\u603b =====\n  \u6539\u5584 {len(improved)} | \u9000\u5316 {len(regressed)} | \u540c\u5206\u53d8\u5316 {len(changed)}')
