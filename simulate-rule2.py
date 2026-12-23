# -*- coding: utf-8 -*-
"""
离线模拟 v2：带护栏的「同 3 位类目优先较小编码」规则。
护栏假设：只有当较小亚目候选有明确临床证据（ExactClinicalMatch 级别的临床版词条命中）时才改写 Top1。
对比各种护栏强度下的准确率影响。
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
    data = []
    for r in rows:
        if r is None or r[0] is None: continue
        data.append({
            'row': r[0],
            'name': r[idx['\u539f\u59cb\u8bca\u65ad\u540d\u79f0']],
            'origSubcat': (r[idx['\u539f\u59cb\u4e3b\u4e9a\u76ee']] or '').strip().upper(),
            'top1Subcat': r[idx['Top1\u63a8\u8350\u4e9a\u76ee']],
            'top1Clin': r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u7f16\u7801']],
            'top1ClinName': r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u540d\u79f0']],
            'status': r[idx['Top1\u88c1\u51b3\u72b6\u6001']],
            'subcatTop1': r[idx['\u4e9a\u76eeTop1\u4e00\u81f4']],
            'clinTop1': r[idx['\u56fd\u4e34Top1\u4e00\u81f4']],
            'top5Sub': r[idx['Top5\u5019\u9009\u4e9a\u76ee\u6c47\u603b']],
            'top5Clin': r[idx['Top5\u5019\u9009\u56fd\u4e34\u6c47\u603b']],
            'notes': r[idx['\u89c4\u5219\u4e0e\u590d\u6838\u63d0\u793a']],
        })
    wb.close()
    return data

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

def parse_top5(text):
    """返回 [(亚目码, 状态, 该亚目下临床候选列表[(码,名,匹配方式)])]"""
    out = []
    if not text: return out
    for part in str(text).split('|'):
        m = re.search(r'#\d+\s+([A-Z]\d\d\.[0-9xX\-]+)', part)
        if not m: continue
        code = m.group(1)
        st = re.search(r'\(([A-Za-z]+)', part)
        out.append((code, st.group(1) if st else '', part))
    return out

def parse_clin_of_sub(sub_summary):
    """从 Top5 亚目汇总项里抽出该亚目下的临床候选: [(码,名,方式)]"""
    out = []
    for m in re.finditer(r'([A-Z]\d\d\.[0-9xX]+)\s+([^\(]+)\(([A-Za-z]+)\)', sub_summary):
        out.append((m.group(1), m.group(2).strip(), m.group(3)))
    return out

data = load()
print(f'总记录 {len(data)}\n')

# 拆解 Top5 汇总：Top5 亚目与 Top5 临床是两张独立表，需按顺序对应
# Top5候选国临汇总 形如 '#1 A04.4(...) | #2 A04.0(...)'
def parse_top5_clin(text):
    out = []
    if not text: return out
    for part in str(text).split('|'):
        m = re.search(r'#\d+\s+([A-Z]\d\d\.[0-9xX]+)\s+([^\(]+)\(([A-Za-z]+)\)', part)
        if m:
            out.append((m.group(1), m.group(2).strip(), m.group(3)))
    return out

print('=' * 72)
print('护栏方案对比：同 3 位类目内改写 Top1 为较小编码')
print('=' * 72)

def evaluate(rule_name, should_switch):
    imp = reg = 0; sw = 0
    imp_rows = []; reg_rows = []
    for d in data:
        top1 = d['top1Subcat']
        if not top1: continue
        c1 = cat3_of(top1)
        if not c1: continue
        cur = subcat_num(top1)
        if cur is None: continue
        subs = parse_top5(d['top5Sub'])
        cand = []
        for code, st, summary in subs:
            if cat3_of(code) != c1: continue
            cn = subcat_num(code)
            if cn is None or cn >= cur: continue
            cand.append((cn, code, st, summary))
        if not cand: continue
        minval = min(x[0] for x in cand)
        pool = [x for x in cand if x[0] == minval]
        pool.sort(key=lambda x: x[1])
        newcode = pool[0][1]
        if not should_switch(d, top1, pool[0]):
            continue
        sw += 1
        old_ok = truthy(d['subcatTop1'])
        new_ok = (newcode == d['origSubcat'])
        if new_ok and not old_ok: imp += 1; imp_rows.append((d, top1, newcode, pool))
        elif old_ok and not new_ok: reg += 1; reg_rows.append((d, top1, newcode, pool))
    print(f'\n【{rule_name}】')
    print(f'  触发改写: {sw} 条')
    print(f'  亚目Top1 改善: {imp}    退化: {reg}    净: {imp-reg:+d}')
    return imp, reg, imp_rows, reg_rows

# 护栏 0：无条件（朴素规则）
evaluate('护栏0: 无条件取同类目最小亚目', lambda d, t1, p: True)

# 护栏 1：仅当较小亚目有 ExactClinicalMatch 级别的临床版命中
def g1(d, t1, p):
    code, st, summary = p[1], p[2], p[3]
    clins = parse_clin_of_sub(summary)
    return any(c[2] == 'ExactClinicalMatch' for c in clins)
evaluate('护栏1: 较小亚目须有 ExactClinicalMatch 临床词条', g1)

# 护栏 2：护栏1 + 较小亚目决策状态不得低于 Conditional（排除 SemanticConflict/Rejected）
def g2(d, t1, p):
    if not g1(d, t1, p): return False
    return p[2] not in ('SemanticConflict', 'RejectedByRule')
evaluate('护栏2: 护栏1 + 排除 SemanticConflict 状态', g2)

# 护栏 3：护栏2 + 同 3 位类目内该较小亚目必须是唯一被临床版精确命中的
def g3(d, t1, p):
    if not g2(d, t1, p): return False
    c1 = cat3_of(t1)
    exact_hits = set()
    for code, st, summary in parse_top5(d['top5Sub']):
        if cat3_of(code) != c1: continue
        for c in parse_clin_of_sub(summary):
            if c[2] == 'ExactClinicalMatch':
                exact_hits.add(code)
    return len(exact_hits) == 1
evaluate('护栏3: 护栏2 + 同类目内唯一精确命中', g3)

# 护栏 4：护栏3 + Top1 与新候选同为同 3 位类目且非 dagger/star 组合
def g4(d, t1, p):
    if not g3(d, t1, p): return False
    if '+' in str(t1) or '*' in str(t1): return False
    return True
imp4, reg4, imp_rows4, reg_rows4 = evaluate('护栏4: 护栏3 + 排除 dagger*star 组合码', g4)

print('\n' + '=' * 72)
print('护栏4 改善明细:')
for d, t1, nc, pool in imp_rows4[:40]:
    print(f'  行{d["row"]} 「{d["name"]}」 {t1} -> {nc} (正确={d["origSubcat"]})')
print('\n护栏4 退化明细:')
if not reg_rows4: print('  (无)')
for d, t1, nc, pool in reg_rows4[:40]:
    print(f'  行{d["row"]} 「{d["name"]}」 {t1} -> {nc} (正确={d["origSubcat"]})')
