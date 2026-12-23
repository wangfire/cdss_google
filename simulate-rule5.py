# -*- coding: utf-8 -*-
"""
离线模拟 v5：策略B 的临床码层面影响 + 更严格护栏的对比。
同时评估「放宽下钻限制」路线（让 SemanticConflict 组也能下钻到精确临床词条）的可行性。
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
            'row': r[0], 'name': r[idx['\u539f\u59cb\u8bca\u65ad\u540d\u79f0']],
            'origSubcat': (r[idx['\u539f\u59cb\u4e3b\u4e9a\u76ee']] or '').strip().upper(),
            'origCode': (r[idx['\u539f\u59cb\u8bca\u65ad\u7f16\u7801']] or '').strip().upper(),
            'top1Subcat': (r[idx['Top1\u63a8\u8350\u4e9a\u76ee']] or '').strip().upper(),
            'top1Clin': (r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u7f16\u7801']] or '').strip().upper(),
            'top1ClinName': r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u540d\u79f0']],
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
        m = re.search(r'([A-Z]\d\d\.[0-9xX]+)\s+([^\(]+)\(([A-Za-z]+)\)', part)
        if m: out.append((m.group(1).upper(), m.group(2).strip(), m.group(3)))
    return out

def clin_subcat(code):
    m = re.match(r'^([A-Z]\d\d)\.(\d)', code)
    return f'{m.group(1)}.{m.group(2)}' if m else None

data = load()

def evaluate(name, switch_fn):
    imp = reg = sw = 0; cimp = creg = 0
    imps = []
    for d in data:
        t1 = d['top1Subcat']
        if not t1: continue
        c1 = cat3_of(t1); cur = subcat_num(t1)
        if not c1 or cur is None: continue
        subs = parse_top5_sub(d['top5Sub'])
        clins = parse_top5_clin(d['top5Clin'])
        exact = {}
        for cc, cn, mt in clins:
            if mt == 'ExactClinicalMatch':
                s = clin_subcat(cc)
                if s: exact[s] = (cc, cn)
        cand = []
        for code, st in subs:
            if cat3_of(code) != c1: continue
            cn = subcat_num(code)
            if cn is None or cn >= cur: continue
            cand.append((cn, code, st))
        if not cand: continue
        minval = min(x[0] for x in cand)
        pool = sorted([x for x in cand if x[0] == minval], key=lambda x: x[1])
        target = pool[0]
        if not switch_fn(d, t1, target, pool, exact): continue
        sw += 1
        old_ok = truthy(d['subcatTop1']); new_ok = (target[1] == d['origSubcat'])
        if new_ok and not old_ok: imp += 1; imps.append((d,t1,target))
        elif old_ok and not new_ok: reg += 1
        # 临床码层面：改写后 Top1 临床码应为该亚目下的精确匹配码
        if target[1] in exact:
            newclin = exact[target[1]][0]
            oldcok = truthy(d['clinTop1'])
            newcok = (newclin == d['origCode'])
            if newcok and not oldcok: cimp += 1
            elif oldcok and not newcok: creg += 1
    print(f'【{name}】')
    print(f'   触发 {sw} | 亚目: 改善 {imp} 退化 {reg} 净 {imp-reg:+d} | 临床码: 改善 {cimp} 退化 {creg} 净 {cimp-creg:+d}')
    return imp, reg, cimp, creg, imps

print('=' * 74)
print('各护栏策略对比')
print('=' * 74)

evaluate('策略A 无条件取同类目最小亚目（用户原始规则）', lambda d,t,p,pl,e: True)

def gB(d,t,p,pl,e): return p[1] in e
evaluate('策略B 较小亚目有 ExactClinicalMatch 临床证据', gB)

def gB2(d,t,p,pl,e): return p[1] in e and p[2] != 'SemanticConflict'
evaluate('策略B2 = B + 排除 SemanticConflict', gB2)

def gB3(d,t,p,pl,e): return p[1] in e and '+' not in t and '*' not in t
evaluate('策略B3 = B + 排除 dagger*star Top1', gB3)

# 严格版：要求较小亚目是同类目内唯一的精确命中亚目
def gB4(d,t,p,pl,e):
    if p[1] not in e: return False
    c1 = cat3_of(t)
    same = [s for s in e if cat3_of(s) == c1]
    return len(same) == 1
i,r,ci,cr,imps = evaluate('策略B4 = B + 同类目唯一精确命中', gB4)

print('\n' + '=' * 74)
print('策略B4 改善样例（按类目分布）')
catcnt = collections.Counter()
for d,t,tt in imps:
    catcnt[cat3_of(t)] += 1
print('  类目分布:', dict(catcnt.most_common(12)))
print()
for d,t,tt in imps[:12]:
    print(f'  行{d["row"]} 「{d["name"]}」 {t} -> {tt[1]} (正确={d["origSubcat"]})')

# ---------- 评估「放宽下钻」路线 ----------
print('\n' + '=' * 74)
print('路线B 评估：若让 SemanticConflict 组也参与临床下钻')
print('=' * 74)
# 统计: 有 SemanticConflict 候选组且诊断明确含病原体血清型的案例数
conf_with_exact = 0
conf_total = 0
for d in data:
    subs = parse_top5_sub(d['top5Sub'])
    clins = parse_top5_clin(d['top5Clin'])
    exact = {clin_subcat(cc) for cc, cn, mt in clins if mt == 'ExactClinicalMatch'}
    for code, st in subs:
        if st == 'SemanticConflict':
            conf_total += 1
            if code in exact: conf_with_exact += 1
            break
print(f'  含 SemanticConflict 候选组的诊断: {conf_total}')
print(f'  其中 SemanticConflict 亚目同时有 ExactClinicalMatch 证据: {conf_with_exact}')
print('  说明：当前 SemanticConflict 组被禁止下钻，故其亚目通常不在 Top5 临床候选中；')
print('        放宽后这些组才能拿到精确临床码 —— 这正是大肠杆菌 12 例的缺口所在。')
