# -*- coding: utf-8 -*-
"""
离线模拟 v4：修复 Top5 临床汇总解析，并对比两类改写策略：
  策略A（排序规则）：同 3 位类目内改写 Top1 为较小编码
  策略B（证据规则）：仅当较小亚目在 Top5 临床候选中存在 ExactClinicalMatch 时改写
关键判据：较小亚目是否真的能落到临床版精确词条。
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
            'notes': r[idx['\u89c4\u5219\u4e0e\u590d\u6838\u63d0\u793a']] or '',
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
    """'A04.400 肠道大肠杆菌感染，其他的(FeatureMatched) | ...' -> [(码,名,方式)]"""
    out = []
    for part in str(text).split('|'):
        m = re.search(r'([A-Z]\d\d\.[0-9xX]+)\s+([^\(]+)\(([A-Za-z]+)\)', part)
        if m: out.append((m.group(1).upper(), m.group(2).strip(), m.group(3)))
    return out

data = load()
print(f'总记录 {len(data)}\n')

# 临床候选按 3 位类目 + 亚目 前缀归组
def clin_subcat(code):
    """A04.000x001 -> A04.0 ; A04.402 -> A04.4"""
    m = re.match(r'^([A-Z]\d\d)\.(\d)', code)
    return f'{m.group(1)}.{m.group(2)}' if m else None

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
        exact_subs = set()
        for cc, cn, mt in clins:
            if mt == 'ExactClinicalMatch':
                s = clin_subcat(cc)
                if s: exact_subs.add(s)
        cand = []
        for code, st in subs:
            if cat3_of(code) != c1: continue
            cn = subcat_num(code)
            if cn is None or cn >= cur: continue
            cand.append((cn, code, st, code in exact_subs))
        if not cand: continue
        minval = min(x[0] for x in cand)
        pool = [x for x in cand if x[0] == minval]
        pool.sort(key=lambda x: x[1])
        target = pool[0]
        if not switch_fn(d, t1, target, pool, exact_subs): continue
        sw += 1
        old_ok = truthy(d['subcatTop1'])
        new_ok = (target[1] == d['origSubcat'])
        if new_ok and not old_ok: imp += 1; imps.append((d,t1,target,pool))
        elif old_ok and not new_ok: reg += 1; regs.append((d,t1,target,pool))
    print(f'【{name}】 触发 {sw} | 改善 {imp} | 退化 {reg} | 净 {imp-reg:+d}')
    return imp, reg, imps, regs

print('=' * 72)
print('策略A: 无条件取同类目最小亚目（用户原始规则）')
iA,rA,imA,rgA = evaluate('策略A', lambda d,t,p,pl,e: True)

print('\n策略B: 较小亚目须在 Top5 临床候选中有 ExactClinicalMatch')
def gB(d,t,p,pl,e): return p[3]
iB,rB,imB,rgB = evaluate('策略B', gB)

print('\n策略C: 策略B + 排除 SemanticConflict 状态')
def gC(d,t,p,pl,e): return p[3] and p[2] != 'SemanticConflict'
iC,rC,imC,rgC = evaluate('策略C', gC)

print('\n' + '=' * 72)
print('策略B 改善明细:')
for d,t,tt,pl in imB[:30]:
    print(f'  行{d["row"]} 「{d["name"]}」 {t} -> {tt[1]} (正确={d["origSubcat"]}) 状态={tt[2]}')
print('\n策略B 退化明细:')
if not rgB: print('  (无)')
for d,t,tt,pl in rgB[:30]:
    print(f'  行{d["row"]} 「{d["name"]}」 {t} -> {tt[1]} (正确={d["origSubcat"]}) 状态={tt[2]}')

# ---------- 关键分析：12 个大肠杆菌案例 ----------
print('\n' + '=' * 72)
print('关键分析：12 个大肠杆菌诊断能否被策略B覆盖？')
ecoli = ['\u80a0\u9053\u75c5\u539f\u6027\u5927\u80a0\u6746\u83cc\u611f\u67d3','\u65b0\u751f\u513f\u80a0\u75c5\u6b63\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e',
         '\u80a0\u75c5\u6b63\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e','\u80a0\u6bd2\u6027\u5927\u80a0\u6746\u83cc\u611f\u67d3','\u80a0\u6bd2\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e',
         '\u65b0\u751f\u513f\u80a0\u6bd2\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e','\u80a0\u4fb5\u88ad\u6027\u5927\u80a0\u6746\u83cc\u611f\u67d3','\u80a0\u4fb5\u88ad\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e',
         '\u65b0\u751f\u513f\u80a0\u4fb5\u88ad\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e','\u80a0\u51fa\u8840\u6027\u5927\u80a0\u6746\u83cc\u611f\u67d3','\u80a0\u51fa\u8840\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e',
         '\u65b0\u751f\u513f\u80a0\u51fa\u8840\u6027\u5927\u80a0\u6746\u83cc\u80a0\u708e']
byname = {d['name']: d for d in data}
for nm in ecoli:
    d = byname.get(nm)
    if not d:
        print(f'  「{nm}」 未在评测表中找到'); continue
    subs = parse_top5_sub(d['top5Sub'])
    clins = parse_top5_clin(d['top5Clin'])
    exact_subs = set()
    for cc, cn, mt in clins:
        if mt == 'ExactClinicalMatch':
            s = clin_subcat(cc)
            if s: exact_subs.add(s)
    a04 = [(c,s) for c,s in subs if c.startswith('A04')]
    print(f'  「{nm}」')
    print(f'      Top1={d["top1Subcat"]} 正确亚目={d["origSubcat"]} A04候选={a04} ExactClinicalMatch亚目={exact_subs or "无"}')
