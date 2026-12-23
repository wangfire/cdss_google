# -*- coding: utf-8 -*-
"""
离线模拟 v3：修正证据提取，直接解析 Top5 候选国临汇总（形如
'#1 A04.000x001 新生儿肠致病性大肠杆菌肠炎(ExactClinicalMatch) | #2 ...'）。
护栏：改写 Top1 时要求该较小亚目在 Top5 临床候选中有 ExactClinicalMatch 证据。
"""
import openpyxl, sys, re, collections

sys.stdout.reconfigure(encoding='utf-8')

PATH = r'D:\CDSS_Google\artifacts\bench-FINAL.xlsx'
SHEET = '\u5168\u91cf\u5339\u914d\u5bf9\u7167\u660e\u7ec6'

def load():
    wb = openpyxl.load_workbook(PATH, read_only=True, data_only=True)
    ws = wb[SHEET]
    rows = ws.iter_rows(values_only=True)
    hdr = None
    for r in rows:
        if r and r[0] == '\u884c\u53f7':
            hdr = list(r); break
    idx = {n: i for i, n in enumerate(hdr)}
    out = []
    for r in rows:
        if r is None or r[0] is None: continue
        out.append({
            'row': r[0],
            'name': r[idx['\u539f\u59cb\u8bca\u65ad\u540d\u79f0']],
            'origSubcat': (r[idx['\u539f\u59cb\u4e3b\u4e9a\u76ee']] or '').strip().upper(),
            'top1Subcat': (r[idx['Top1\u63a8\u8350\u4e9a\u76ee']] or '').strip().upper(),
            'top1Clin': (r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u7f16\u7801']] or '').strip().upper(),
            'status': r[idx['Top1\u88c1\u51b3\u72b6\u6001']],
            'subcatTop1': r[idx['\u4e9a\u76eeTop1\u4e00\u81f4']],
            'clinTop1': r[idx['\u56fd\u4e34Top1\u4e00\u81f4']],
            'top5Sub': r[idx['Top5\u5019\u9009\u4e9a\u76ee\u6c47\u603b']] or '',
            'top5Clin': r[idx['Top5\u5019\u9009\u56fd\u4e34\u6c47\u603b']] or '',
        })
    wb.close()
    return out

def truthy(v):
    if v is None: return False
    if isinstance(v, bool): return v
    return str(v).strip().lower() in ('true','1','yes','\u662f','y')

def cat3_of(code):
    if not code: return None
    m = re.match(r'^([A-Z]\d\d)', str(code).strip().upper())
    return m.group(1) if m else None

def subcat_num(code):
    if not code: return None
    m = re.match(r'^([A-Z]\d\d)\.(\d+)', str(code).strip().upper())
    if not m: return None
    return (int(m.group(1)[1:]), m.group(2))

def parse_top5_sub(text):
    out = []
    for part in str(text).split('|'):
        m = re.search(r'#\d+\s+([A-Z]\d\d\.[0-9xX\-]+)\s*\(([A-Za-z]+)', part)
        if m: out.append((m.group(1).upper(), m.group(2)))
    return out

def parse_top5_clin(text):
    out = []
    for part in str(text).split('|'):
        m = re.search(r'#\d+\s+([A-Z]\d\d\.[0-9xX]+)\s+([^\(]+)\(([A-Za-z]+)\)', part)
        if m: out.append((m.group(1).upper(), m.group(2).strip(), m.group(3)))
    return out

data = load()
print(f'总记录 {len(data)}\n')

# 样本检查
print('--- 样本：行82「肠道病原性大肠杆菌感染」 ---')
for d in data:
    if str(d['row']) == '82':
        print(f"  Top1亚目={d['top1Subcat']} Top1临床={d['top1Clin']} 裁决={d['status']}")
        print(f"  Top5亚目: {parse_top5_sub(d['top5Sub'])}")
        print(f"  Top5临床: {parse_top5_clin(d['top5Clin'])}")
        break

def evaluate(name, switch_fn):
    imp = reg = sw = 0
    imps = []; regs = []
    for d in data:
        t1 = d['top1Subcat']
        if not t1: continue
        c1 = cat3_of(t1); cur = subcat_num(t1)
        if not c1 or cur is None: continue
        subs = parse_top5_sub(d['top5Sub'])
        clins = parse_top5_clin(d['top5Clin'])
        # 每个亚目 -> 该亚目下的临床候选
        clin_by_sub = collections.defaultdict(list)
        for cc, cn, mt in clins:
            clin_by_sub[cat3_of(cc) + '|' + cc[:5]].append((cc, cn, mt))
        cand = []
        for code, st in subs:
            if cat3_of(code) != c1: continue
            cn = subcat_num(code)
            if cn is None or cn >= cur: continue
            key = c1 + '|' + code[:5]
            cand.append((cn, code, st, clin_by_sub.get(key, [])))
        if not cand: continue
        minval = min(x[0] for x in cand)
        pool = [x for x in cand if x[0] == minval]
        pool.sort(key=lambda x: x[1])
        target = pool[0]
        if not switch_fn(d, t1, target, pool): continue
        sw += 1
        old_ok = truthy(d['subcatTop1'])
        new_ok = (target[1] == d['origSubcat'])
        if new_ok and not old_ok: imp += 1; imps.append((d, t1, target, pool))
        elif old_ok and not new_ok: reg += 1; regs.append((d, t1, target, pool))
    print(f'\n【{name}】')
    print(f'  触发改写 {sw} | 亚目Top1 改善 {imp} | 退化 {reg} | 净 {imp-reg:+d}')
    return imp, reg, imps, regs

# 护栏0：无条件
evaluate('护栏0: 无条件取同类目最小亚目', lambda d,t,p,pl: True)

# 护栏1：较小亚目在 Top5 临床候选中有 ExactClinicalMatch
def g1(d,t,p,pl):
    return any(c[2] == 'ExactClinicalMatch' for c in p[3])
i1,r1,im1,rg1 = evaluate('护栏1: 较小亚目须有 ExactClinicalMatch 临床证据', g1)

# 护栏2：护栏1 + 较小亚目裁决状态不过于差
def g2(d,t,p,pl):
    if not g1(d,t,p,pl): return False
    return p[2] not in ('SemanticConflict','RejectedByRule')
i2,r2,im2,rg2 = evaluate('护栏2: 护栏1 + 排除 SemanticConflict', g2)

# 护栏3：护栏2 + Top1 非 dagger*star 组合
def g3(d,t,p,pl):
    if not g2(d,t,p,pl): return False
    return '+' not in t and '*' not in t
i3,r3,im3,rg3 = evaluate('护栏3: 护栏2 + 排除 dagger*star 组合', g3)

# 护栏4：护栏3 + 新旧亚目共享同 3 位类目且新码更小已保证 + 要求原 Top1 临床码非精确匹配
def g4(d,t,p,pl):
    if not g3(d,t,p,pl): return False
    return not any(c[2]=='ExactClinicalMatch' for c in [('','','')] )  # placeholder
# 护栏4': 护栏3 + 排除 Top1 已经是精确临床命中的情形（那本就更对）
def g4p(d,t,p,pl):
    if not g3(d,t,p,pl): return False
    return d['top1Clin'] not in [c[0] for c in p[3]]
i4,r4,im4,rg4 = evaluate('护栏4: 护栏3 + 排除 Top1 已是精确临床命中', g4p)

print('\n' + '=' * 72)
print('护栏1 改善明细:')
for d,t,tt,pl in im1[:30]:
    print(f'  行{d["row"]} 「{d["name"]}」 {t} -> {tt[1]} (正确={d["origSubcat"]}) 状态={tt[2]}')
print('\n护栏1 退化明细:')
if not rg1: print('  (无)')
for d,t,tt,pl in rg1[:30]:
    print(f'  行{d["row"]} 「{d["name"]}」 {t} -> {tt[1]} (正确={d["origSubcat"]}) 状态={tt[2]}')
