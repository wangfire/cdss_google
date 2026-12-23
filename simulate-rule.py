# -*- coding: utf-8 -*-
"""
离线模拟：在国临 V2.0 全量评测明细上，评估「同 3 位类目下优先推荐亚目较小编码」规则的全局影响。
不修改引擎代码，纯数据分析。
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
            'origCode': r[idx['\u539f\u59cb\u8bca\u65ad\u7f16\u7801']],
            'origSubcat': r[idx['\u539f\u59cb\u4e3b\u4e9a\u76ee']],
            'origCat3': r[idx['\u539f\u59cb3\u4f4d\u7c7b\u76ee']],
            'top1Subcat': r[idx['Top1\u63a8\u8350\u4e9a\u76ee']],
            'top1Clin': r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u7f16\u7801']],
            'top1ClinName': r[idx['Top1\u63a8\u8350\u56fd\u4e34V2.0\u540d\u79f0']],
            'status': r[idx['Top1\u88c1\u51b3\u72b6\u6001']],
            'subcatTop1': r[idx['\u4e9a\u76eeTop1\u4e00\u81f4']],
            'subcatTopN': r[idx['\u4e9a\u76eeTopN\u547d\u4e2d']],
            'clinTop1': r[idx['\u56fd\u4e34Top1\u4e00\u81f4']],
            'clinTopN': r[idx['\u56fd\u4e34TopN\u547d\u4e2d']],
            'cat3Top1': r[idx['3\u4f4d\u7c7b\u76eeTop1\u4e00\u81f4']],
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
    """从亚目码提取可比较的数值键：A04.4 -> (4,4)  A04.400 -> (4,400)"""
    if not code: return None
    s = str(code).strip().upper()
    m = re.match(r'^([A-Z]\d\d)\.(\d+)', s)
    if not m: return None
    return (int(m.group(1)[1:]), m.group(2))

def parse_top5_subcats(text):
    """解析 Top5 候选亚目汇总：'#1 A04.4(ExactPathMatch,路径2条) | #2 A09.0(...)'"""
    if not text: return []
    out = []
    for part in str(text).split('|'):
        m = re.search(r'#\d+\s+([A-Z]\d\d\.[0-9xX\-]+)', part)
        if m:
            code = m.group(1)
            st = re.search(r'\(([A-Za-z]+)', part)
            out.append((code, st.group(1) if st else ''))
    return out

data = load()
print(f'总记录: {len(data)}\n')

# ---------- 统计 1: Top5 中同一 cat3 出现多个亚目的频次 ----------
multi = 0
examples = collections.Counter()
cat3_span = collections.Counter()
for d in data:
    subs = parse_top5_subcats(d['top5Sub'])
    byc = collections.defaultdict(list)
    for code, st in subs:
        c = cat3_of(code)
        if c: byc[c].append((code, st))
    for c, lst in byc.items():
        if len(lst) > 1:
            multi += 1
            cat3_span[c] += 1
            examples[(d['name'], c)] += 1
            break

print('=' * 70)
print('统计1: Top5 候选中同一 3 位类目出现多个亚目的诊断数')
print(f'  命中: {multi} / {len(data)} = {multi/len(data)*100:.2f}%')
print('  Top5 内多亚目的 3 位类目 Top10:')
for c, n in cat3_span.most_common(10):
    print(f'    {c}: {n}')
print()

# ---------- 统计 2: 当前 Top1 与"同类目较小编码"规则的差距 ----------
# 场景A: 当前 Top1 是较大亚目，同 cat3 内存在较小亚目候选
would_change_A = []
would_change_B = []
for d in data:
    subs = parse_top5_subcats(d['top5Sub'])
    top1 = d['top1Subcat']
    if not top1: continue
    c1 = cat3_of(top1)
    if not c1: continue
    same = [(code, st) for code, st in subs if cat3_of(code) == c1]
    if len(same) <= 1: continue
    nums = [(subcat_num(code), code, st) for code, st in same]
    nums = [n for n in nums if n[0] is not None]
    if len(nums) <= 1: continue
    minnum = min(n[0] for n in nums)
    mincodes = [n for n in nums if n[0] == minnum]
    cur = subcat_num(top1)
    if cur and cur > minnum:
        would_change_A.append((d, mincodes[0][1], top1, [n[1] for n in nums]))
    # 场景B: 当前 Top1 与最小码同 cat3 但不同值（需完整重排）
    elif cur and cur < minnum:
        would_change_B.append((d, mincodes[0][1], top1, [n[1] for n in nums]))

print('=' * 70)
print('统计2: 当前 Top1 亚目 > 同类目内最小亚目（规则会改写 Top1）')
print(f'  命中: {len(would_change_A)} / {len(data)} = {len(would_change_A)/len(data)*100:.2f}%')
print()
print('统计2b: 当前 Top1 亚目 < 同类目内最小亚目（规则下 Top1 反而会变差/异常）')
print(f'  命中: {len(would_change_B)}')
for d, mn, t1, allsubs in would_change_B[:15]:
    print(f'    行{d["row"]} 「{d["name"]}」 Top1={t1} 同类目={allsubs}')
print()

# ---------- 统计 3: 规则后准确率推演 ----------
# 规则: 同 3 位类目内，若存在更小亚目且其状态「不比 Top1 差」，则 Top1 改为该较小亚目
def status_rank(st):
    return {'ExactPathMatch':5,'MultiPathSameCode':4,'RulePending':3,'PartialPathMatch':2,
            'ConditionalCandidate':1,'SemanticConflict':0}.get(st, 0)

improve = 0; regress = 0; same_cnt = 0
detailed = []
for d in data:
    subs = parse_top5_subcats(d['top5Sub'])
    top1 = d['top1Subcat']
    if not top1: continue
    c1 = cat3_of(top1)
    if not c1: continue
    same = [(code, st) for code, st in subs if cat3_of(code) == c1]
    if len(same) <= 1: continue
    cur = subcat_num(top1)
    cand = [(subcat_num(code), code, st) for code, st in same]
    cand = [x for x in cand if x[0] is not None and x[0] < cur] if cur else []
    if not cand: continue
    # 取数值最小者；并列时取状态最好的
    minval = min(x[0] for x in cand)
    pool = [x for x in cand if x[0] == minval]
    pool.sort(key=lambda x: (-status_rank(x[2]), x[1]))
    newcode = pool[0][1]
    # 新码是否正确？以原始主亚目为准
    orig = (d['origSubcat'] or '').strip().upper()
    old_ok = truthy(d['subcatTop1']); new_ok = (newcode.upper() == orig)
    if new_ok and not old_ok: improve += 1; detailed.append(('IMP', d, newcode, top1, subs))
    elif old_ok and not new_ok: regress += 1; detailed.append(('REG', d, newcode, top1, subs))
    else: same_cnt += 1

print('=' * 70)
print('统计3: 仅按「同cat3取最小亚目」重排 Top1 的准确率变化（粗略推演）')
print(f'  亚目Top1 改善: {improve}')
print(f'  亚目Top1 退化: {regress}')
print(f'  不变:          {same_cnt}')
print()
print('--- 改善明细（最多 25 条）---')
n = 0
for kind, d, newcode, top1, subs in detailed:
    if kind != 'IMP': continue
    n += 1
    if n > 25: break
    print(f'  行{d["row"]} 「{d["name"]}」')
    print(f'      Top1: {top1} -> {newcode}   (原始正确亚目={d["origSubcat"]})')
    print(f'      同类目候选: {[(c,s) for c,s in subs]}')
print()
print('--- 退化明细（最多 25 条）---')
n = 0
for kind, d, newcode, top1, subs in detailed:
    if kind != 'REG': continue
    n += 1
    if n > 25: break
    print(f'  行{d["row"]} 「{d["name"]}」')
    print(f'      Top1: {top1} -> {newcode}   (原始正确亚目={d["origSubcat"]})')
    print(f'      同类目候选: {[(c,s) for c,s in subs]}')
