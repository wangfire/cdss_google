(() => {
  const PRESETS = [
    { label: '药物过量引起的局部过敏', text: '药物过量引起的局部过敏', tag: 'TC-STD-014 · 4路径+转引' },
    { label: '痢疾志贺菌痢疾', text: '痢疾志贺菌痢疾', tag: 'TC-STD-016 · A03.0 / A03.000x001' },
    { label: '弗氏志贺菌引起的细菌性痢疾', text: '弗氏志贺菌引起的细菌性痢疾', tag: 'TC-STD-017 · A03.1 · 深层21689+感染11839' },
    { label: '福氏志贺菌痢疾', text: '福氏志贺菌痢疾', tag: 'TC-STD-017 · A03.1 · 同义归一+独立主导词10216' },
    { label: '鲍氏志贺菌痢疾', text: '鲍氏志贺菌痢疾', tag: 'TC-STD-018 · A03.2 · 鲍氏→波氏同义归一' },
    { label: '波氏志贺菌引起的细菌性痢疾', text: '波氏志贺菌引起的细菌性痢疾', tag: 'TC-STD-018 · A03.2 · 深层21688' },
    { label: '宋内志贺菌引起的细菌性痢疾', text: '宋内志贺菌引起的细菌性痢疾', tag: 'TC-STD-018 · A03.3 · 复合病名还原' },
    { label: '新生儿肠致病性大肠杆菌肠炎', text: '新生儿肠致病性大肠杆菌肠炎', tag: 'TC-STD-020 · A04.4 主推 · A04.0错挂降级' },
    { label: '肠致病性大肠杆菌肠炎', text: '肠致病性大肠杆菌肠炎', tag: 'TC-STD-021 · A04.4 主推 · A04.0待核验' },
    { label: '肠道病原性大肠杆菌感染', text: '肠道病原性大肠杆菌感染', tag: 'TC-STD-021 · A04.4/A04.9 · A04.000告警' },
    { label: '肠毒性大肠杆菌感染', text: '肠毒性大肠杆菌感染', tag: 'TC-STD-022 · ETEC · A04.100待核验' },
    { label: '肠毒性大肠杆菌肠炎', text: '肠毒性大肠杆菌肠炎', tag: 'TC-STD-022 · A04.1错挂降级' },
    { label: '小肠结肠耶尔森菌性小肠炎', text: '小肠结肠耶尔森菌性小肠炎', tag: 'TC-STD-023 · A04.6 / A04.600 精确' },
    { label: '耶尔森菌肠炎', text: '耶尔森菌肠炎', tag: 'TC-STD-024 · A04.6 属级不补全菌种' },
    { label: '艰难梭状芽孢杆菌性小肠结肠炎', text: '艰难梭状芽孢杆菌性小肠结肠炎', tag: 'TC-STD-025 · A04.7 / A04.700 精确' },
    { label: '假膜性肠炎［难辨梭状芽孢杆菌肠炎］', text: '假膜性肠炎［难辨梭状芽孢杆菌肠炎］', tag: 'TC-STD-026 · A04.7 双证据归并' },
    { label: '抗生素相关性肠炎', text: '抗生素相关性肠炎', tag: 'TC-STD-027 · K52.9/K52.1 条件候选·无A04.7' },
    { label: '细菌性肠道感染，其他特指的', text: '细菌性肠道感染，其他特指的', tag: 'TC-STD-028 · A04.8 · 42799>42801' },
    { label: '产气杆菌肠炎', text: '产气杆菌肠炎', tag: 'TC-STD-029 · A04.8 专属路径 42741' },
    { label: '金黄色葡萄球菌肠炎', text: '金黄色葡萄球菌肠炎', tag: 'TC-STD-031 · A04.8 专属路径 42789' },
    { label: '吡邻单胞菌肠炎', text: '吡邻单胞菌肠炎', tag: 'TC-STD-032 · A04.8 通用路径·条件候选' },
    { label: '铜绿假单胞菌肠炎', text: '铜绿假单胞菌肠炎', tag: 'TC-STD-036 · 跨类别·无肠炎专属路径' },
    { label: '副溶血弧菌肠炎', text: '副溶血弧菌肠炎', tag: 'TC-STD-037 · 食物中毒A05.3已隔离' },
    { label: '志贺菌痢疾（未明确菌种）', text: '志贺菌痢疾', tag: 'TC-STD-016 · 泛指 A03.9 不误升' },
    { label: '痢疾杆菌痢疾', text: '痢疾杆菌痢疾', tag: 'TC-STD-016 · 第一卷索引词 A03.0' },
    { label: '气管支气管淋巴结结核，病理(+)', text: '气管支气管淋巴结结核，病理(+)', tag: '双链汇合 · A15.4 / A15.403' },
    { label: '布氏杆菌性葡萄膜炎', text: '布氏杆菌性葡萄膜炎', tag: '病原体构词 · A23.9 / A23.900x003' },
    { label: '食物中毒引起的鼻息肉', text: '食物中毒引起的鼻息肉', tag: 'TC-INDEX-FOOD-001 · 分支隔离 J33.9' },
    { label: '古典生物型霍乱', text: '古典生物型霍乱', tag: 'TC-CHOLERA-001 · 双路径交叉验证 A00.0' },
    { label: '急性阑尾炎', text: '急性阑尾炎', tag: '通用动态词表 · K35' },
    { label: '肺炎链球菌性肺炎', text: '肺炎链球菌性肺炎', tag: '通用动态词表 · J13' },
    { label: '伤寒并发支气管炎', text: '伤寒并发支气管炎', tag: 'TC-STD-001 · 并发' },
    { label: '结核性胸膜炎（未做痰培养及组织学检查）', text: '结核性胸膜炎（未做痰培养及组织学检查）', tag: 'TC-STD-002 · 检查态' },
    { label: '脑膜炎双球菌败血症', text: '脑膜炎双球菌败血症', tag: 'TC-STD-006 · 转引' },
    { label: '对青霉素耐药的肺结核', text: '对青霉素耐药的肺结核', tag: 'TC-STD-008 · 耐药码' },
    { label: '操作后疱疹感染，明确为手术伤口感染', text: '操作后疱疹感染，明确为手术伤口感染', tag: 'TC-STD-012B · T81.4(3路)+B00.9(2路) RulePending' },
    { label: '操作后疱疹感染，感染部位未说明', text: '操作后疱疹感染，感染部位未说明', tag: 'TC-STD-012A · 仅B00.9 拦截T81.4' },
    { label: '肠致病性大肠杆菌肠炎', text: '肠致病性大肠杆菌肠炎', tag: 'TC-STD-009 · 脏数据拦截' },
    { label: '沙门菌脓毒血症', text: '沙门菌脓毒血症', tag: 'TC-STD-009 · 多主导词交叉验证 A02.1' },
    { label: '副伤寒甲', text: '副伤寒甲', tag: 'TC-STD-010 · 分型与转引多路径 A01.1' },
    { label: '副伤寒', text: '副伤寒', tag: 'TC-STD-010 · 未特指分型 A01.4' },
    { label: '局限性沙门菌感染', text: '局限性沙门菌感染', tag: 'TC-STD-011 · 局部性 NEC 深层匹配 A02.2' },
    { label: '沙门菌性肾小管间质病', text: '沙门菌性肾小管间质病', tag: 'TC-STD-012 · 双重编码 A02.2† N16.0*' },
    { label: '沙门菌感染，其他特指的', text: '沙门菌感染，其他特指的', tag: 'TC-STD-013 · 空编码穿透特指表现 A02.8' },
    { label: '鼠伤寒沙门菌感染', text: '鼠伤寒沙门菌感染', tag: 'TC-STD-014 · 括号限定词识别 A02.9' },
    { label: '亚利桑那菌感染', text: '亚利桑那菌感染', tag: 'TC-STD-015 · 括号病原体与父路径疾病约束 A02.9' },
    { label: '手术后视网膜瘢痕', text: '手术后视网膜瘢痕', tag: 'TC-STD-013 · 术后并发症' }
  ];

  const DIMENSION_LABELS = {
    CoreDisease: '核心疾病',
    ClinicalSubtype: '临床修饰/亚型',
    AnatomicalSite: '解剖部位',
    IndexModifier: '索引修饰词',
    Pathogen: '病原体',
    PathogenSubtype: '病原亚型',
    Etiology: '病因/暴露',
    DrugResistance: '耐药属性',
    DrugSusceptibility: '药敏状态',
    Morphology: '病理形态',
    TreatmentHistory: '治疗史',
    NeonatalContext: '新生儿上下文'
  };

  const DECISION_META = {
    Success: { text: '精确/规则通过', cls: 'badge-success', filter: 'active' },
    ExactPathMatch: { text: '精确路径匹配', cls: 'badge-success', filter: 'active' },
    MultiPathSameCode: { text: '多路径同码汇合', cls: 'badge-success', filter: 'active' },
    ConditionalCandidate: { text: '条件候选', cls: 'badge-info', filter: 'active' },
    UnmappedModifierPending: { text: '含未映射修饰词', cls: 'badge-warn', filter: 'active' },
    MultipleCodeCandidates: { text: '多码并列候选', cls: 'badge-warn', filter: 'active' },
    PartialPathMatch: { text: '降级父码/部分匹配', cls: 'badge-muted', filter: 'active' },
    ExactClinicalMatch: { text: '国临精确匹配', cls: 'badge-success', filter: 'active' },
    FeatureMatched: { text: '修饰特征匹配', cls: 'badge-info', filter: 'active' },
    Alternative: { text: '备选路径', cls: 'badge-info', filter: 'active' },
    Confirmed: { text: '已确认', cls: 'badge-success', filter: 'active' },
    Recommended: { text: '推荐编码', cls: 'badge-success', filter: 'active' },
    RulePending: { text: '待规则复核', cls: 'badge-warn', filter: 'active' },
    NeedsManualReview: { text: '需人工复核', cls: 'badge-warn', filter: 'active' },
    SemanticConflict: { text: '语义冲突/存疑', cls: 'badge-warn', filter: 'suspect' },
    Suspect: { text: '存疑路径', cls: 'badge-warn', filter: 'suspect' },
    RejectedByRule: { text: '规则硬排除', cls: 'badge-danger', filter: 'suspect' },
    Rejected: { text: '已硬排除', cls: 'badge-danger', filter: 'suspect' }
  };

  const TEST_STATUS_META = {
    PresentPositive: { text: '阳性/证实', cls: 'badge-success' },
    PresentNegative: { text: '阴性', cls: 'badge-muted' },
    NotPerformed: { text: '未做检查', cls: 'badge-warn' },
    NotMentioned: { text: '未提及', cls: 'badge-muted' },
    Unknown: { text: '未知', cls: 'badge-info' },
    NotApplicable: { text: '不适用', cls: 'badge-muted' }
  };

  const SEMANTIC_META = {
    Valid: { text: 'Valid 语义通过', cls: 'badge-success' },
    Conditional: { text: 'Conditional 条件通过', cls: 'badge-info' },
    Suspect: { text: 'Suspect 数据/语义存疑', cls: 'badge-warn' },
    Rejected: { text: 'Rejected 语义排斥', cls: 'badge-danger' }
  };

  let lastResponse = null;
  let activeFilter = 'all';

  const $ = (id) => document.getElementById(id);

  function esc(str) {
    if (str === null || str === undefined) return '';
    return String(str)
      .replaceAll('&', '&amp;')
      .replaceAll('<', '&lt;')
      .replaceAll('>', '&gt;')
      .replaceAll('"', '&quot;')
      .replaceAll("'", '&#39;');
  }

  async function apiFetch(url, options = {}) {
    const resp = await fetch(url, {
      headers: { 'Content-Type': 'application/json', ...(options.headers || {}) },
      ...options
    });
    const text = await resp.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = text; }
    if (!resp.ok) {
      const msg = (data && (data.error || data.title || data.message)) || `HTTP ${resp.status}`;
      throw new Error(msg);
    }
    return data;
  }

  async function loadSystemStatus() {
    const healthBadge = $('healthBadge');
    const datasetBadge = $('datasetBadge');
    try {
      const h = await fetch('/health');
      const hText = await h.text();
      if (h.ok) {
        healthBadge.className = 'status-pill status-ok';
        healthBadge.innerHTML = `<span class="dot"></span><span>API ${esc(hText || 'Healthy')}</span>`;
      } else {
        throw new Error(`HTTP ${h.status}`);
      }
    } catch (err) {
      healthBadge.className = 'status-pill status-err';
      healthBadge.innerHTML = `<span class="dot"></span><span>API 异常: ${esc(err.message)}</span>`;
    }

    try {
      const ds = await apiFetch('/api/v1/icd/datasets/active');
      datasetBadge.textContent = `索引 ${ds.commonIndexVersion} (${Number(ds.commonIndexNodeCount).toLocaleString()} 节点) · 国临 ${ds.clinicalV2Version} (${Number(ds.clinicalV2CodeCount).toLocaleString()} 编码)`;
    } catch (err) {
      datasetBadge.textContent = `知识库状态获取失败: ${err.message}`;
    }
  }

  function renderPresets() {
    const container = $('presetList');
    container.innerHTML = PRESETS.map((p, idx) =>
      `<button type="button" class="preset-chip ${idx === 0 ? 'active' : ''}" data-text="${esc(p.text)}" title="${esc(p.tag)}">${esc(p.label)}</button>`
    ).join('');

    container.querySelectorAll('.preset-chip').forEach((btn) => {
      btn.addEventListener('click', () => {
        container.querySelectorAll('.preset-chip').forEach((b) => b.classList.remove('active'));
        btn.classList.add('active');
        $('diagnosisInput').value = btn.dataset.text;
        runMatch();
      });
    });
  }

  async function runMatch() {
    const diagnosisText = $('diagnosisInput').value.trim();
    if (!diagnosisText) return;

    const btn = $('btnMatch');
    btn.disabled = true;
    btn.querySelector('.btn-label').textContent = '匹配中...';

    const payload = {
      diagnosisText,
      context: {
        ageGroup: $('optAgeGroup').value || null,
        sex: $('optSex').value || null,
        encounterType: $('optEncounter').value || null
      },
      options: {
        maxLeadTermCandidates: Number($('optMaxLead').value) || 8,
        enableClinicalV2DrillDown: $('optDrillDown').checked,
        enableClinicalCrossCheckAlert: $('optCrossCheck').checked,
        requireRuleValidation: true,
        includeAlternativePaths: $('optIncludeAlt').checked,
        includeSuspectPaths: $('optIncludeSuspect').checked,
        includeRejected: $('optIncludeSuspect').checked
      }
    };

    try {
      const res = await apiFetch('/api/v1/icd/match', {
        method: 'POST',
        body: JSON.stringify(payload)
      });
      lastResponse = res;
      renderResult(res);
    } catch (err) {
      const alertBox = $('globalAlertBox');
      alertBox.classList.remove('hidden');
      alertBox.innerHTML = `<div class="alert-banner alert-danger">请求失败：${esc(err.message)}</div>`;
    } finally {
      btn.disabled = false;
      btn.querySelector('.btn-label').textContent = '解析并匹配索引链路';
    }
  }

  function renderResult(res) {
    $('emptyState').classList.add('hidden');
    $('workspaceGrid').classList.remove('hidden');
    $('reviewPanel').classList.remove('hidden');
    $('summaryStrip').classList.remove('hidden');
    $('btnToggleJson').disabled = false;

    renderSummaryStrip(res);
    renderGlobalAlerts(res);
    renderParsedPanel(res);
    renderCandidateGroups(res);
    prefillReviewForm(res);
    loadReviewHistory(res.matchId);
  }

  function renderSummaryStrip(res) {
    const stMeta = DECISION_META[res.requestStatus] || { text: res.requestStatus, cls: 'badge-info' };
    const sumReq = $('sumRequestStatus');
    sumReq.className = `badge ${stMeta.cls}`;
    sumReq.textContent = `${res.requestStatus} (${stMeta.text})`;

    $('sumStrategy').textContent = res.strategyCode || '-';
    $('sumMatchId').textContent = res.matchId || '-';
    $('sumGroupCount').textContent = `${(res.candidateGroups || []).length} 组`;
    $('sumManualFlag').innerHTML = res.requiresManualReview
      ? '<span class="badge badge-warn">是 (Needs Review)</span>'
      : '<span class="badge badge-success">否</span>';
    $('sumDuration').textContent = `${res.durationMs} ms`;
  }

  function renderGlobalAlerts(res) {
    const box = $('globalAlertBox');
    const items = [];

    if (res.redirectSemanticConflicts && res.redirectSemanticConflicts.length > 0) {
      res.redirectSemanticConflicts.forEach((rc) => {
        const altStr = (rc.alternativePaths || []).join(' / ');
        items.push(`<div class="alert-banner"><strong>转引语义冲突提示 [${esc(rc.decisionStatus)}]</strong>：转引链 <code>${esc(rc.redirectSource)}</code> → 目标 <code>${esc(rc.redirectTargetPath)} (${esc(rc.redirectCode)})</code>；一般替代路径 <code>${esc(altStr)} (${esc(rc.alternativeCode)})</code> — ${esc(rc.semanticConflict)}</div>`);
      });
    }

    if (res.clinicalCrossCheckAlerts && res.clinicalCrossCheckAlerts.length > 0) {
      res.clinicalCrossCheckAlerts.forEach((a) => {
        if (a.alertType === 'CrossCategoryExactClinicalTerm') {
          items.push(`<div class="alert-banner alert-crosscheck"><strong>WHO 索引结论与国临 V2.0 亚目归类对照 [${esc(a.alertType)}]</strong>：类目 ${esc(a.category3Prefix)} 下国临 V2.0 收录同名词条 <code>${esc(a.suggestedClinicalCode)}</code>（${esc(a.suggestedDiseaseName)}，归属亚目 <code>${esc(a.suggestedSubcategory)}</code>）— ${esc(a.reason)}</div>`);
        } else {
          items.push(`<div class="alert-banner"><strong>临床版 V2.0 反向核查预警 [${esc(a.alertType)}]</strong>：类目 ${esc(a.category3Prefix)} 下发现建议细目 <code>${esc(a.suggestedSubcategory)}</code> / 国临码 <code>${esc(a.suggestedClinicalCode)}</code>（${esc(a.suggestedDiseaseName)}）— ${esc(a.reason)}</div>`);
        }
      });
    }

    if (res.manualReviewItems && res.manualReviewItems.length > 0) {
      items.push(`<div class="alert-banner alert-info"><strong>规则/复核待办项：</strong>${res.manualReviewItems.map(esc).join('；')}</div>`);
    }

    if (items.length === 0) {
      box.classList.add('hidden');
      box.innerHTML = '';
    } else {
      box.classList.remove('hidden');
      box.innerHTML = items.join('');
    }
  }

  function renderHighlightedText(parsed) {
    const text = parsed.normalizedText || parsed.originalText || '';
    const spans = [];

    (parsed.entities || []).forEach((e) => {
      if (typeof e.textStart === 'number' &&
          typeof e.textLength === 'number' &&
          e.textLength > 0 &&
          e.textStart >= 0 &&
          e.textStart + e.textLength <= text.length &&
          e.source !== 'compound') {
        spans.push({
          textStart: e.textStart,
          textLength: e.textLength,
          cls: DIMENSION_LABELS[e.dimension] ? `dim-${e.dimension}` : 'dim-Other',
          tip: `${DIMENSION_LABELS[e.dimension] || e.dimension} | 规范值: ${e.normalizedValue} | 来源: ${e.source} | 置信度: ${e.confidence}`
        });
      }
    });

    (parsed.testEvidences || []).forEach((t) => {
      if (typeof t.textStart === 'number' &&
          typeof t.textLength === 'number' &&
          t.textLength > 0 &&
          t.textStart >= 0 &&
          t.textStart + t.textLength <= text.length) {
        const tm = TEST_STATUS_META[t.status] || { text: t.status };
        spans.push({
          textStart: t.textStart,
          textLength: t.textLength,
          cls: 'dim-TestEvidence',
          tip: `检查确认证据 | ${t.testType} | 状态: ${tm.text}`
        });
      }
    });

    // 贪心挑选非重叠最长高亮区间
    const sorted = [...spans].sort((a, b) => a.textStart - b.textStart || b.textLength - a.textLength);
    const chosen = [];
    let cursor = 0;
    for (const s of sorted) {
      if (s.textStart >= cursor) {
        chosen.push(s);
        cursor = s.textStart + s.textLength;
      }
    }

    let html = '';
    let pos = 0;
    for (const s of chosen) {
      if (s.textStart > pos) {
        html += `<span>${esc(text.slice(pos, s.textStart))}</span>`;
      }
      html += `<span class="hl-span ${s.cls}" title="${esc(s.tip)}">${esc(text.slice(s.textStart, s.textStart + s.textLength))}</span>`;
      pos = s.textStart + s.textLength;
    }
    if (pos < text.length) {
      html += `<span>${esc(text.slice(pos))}</span>`;
    }
    $('highlightedText').innerHTML = html || '<span class="muted">（无文本）</span>';
    $('normInputTag').textContent = parsed.normalizedText !== parsed.originalText ? `归一化: "${parsed.normalizedText}"` : '';
  }

  function renderParsedPanel(res) {
    const p = res.parsedDiagnosis || {};
    $('parseConfidenceBadge').textContent = `解析置信度 ${(Number(p.parseConfidence || 0) * 100).toFixed(0)}% · ${p.diseaseCategoryHint || '未分类'}`;

    renderHighlightedText(p);

    const entities = p.entities || [];
    $('entityCount').textContent = entities.length;
    $('entityList').innerHTML = entities.length === 0
      ? '<span class="muted">未抽取出诊断要素</span>'
      : entities.map((e) => {
          const dimName = DIMENSION_LABELS[e.dimension] || e.dimension;
          const dimCls = DIMENSION_LABELS[e.dimension] ? `dim-${e.dimension}` : 'dim-Other';
          return `
            <div class="entity-card">
              <div class="entity-top">
                <span class="entity-name">${esc(e.surfaceText)}</span>
                <span class="badge ${dimCls}">${esc(dimName)}</span>
              </div>
              <div class="entity-meta">
                <span>规范: ${esc(e.normalizedValue)}</span>
                <span class="mono">${esc(e.source)}</span>
              </div>
            </div>`;
        }).join('');

    const tests = p.testEvidences || [];
    $('testEvidenceList').innerHTML = tests.length === 0
      ? '<span class="muted">无显式检查/证实陈述</span>'
      : tests.map((t) => {
          const m = TEST_STATUS_META[t.status] || { text: t.status, cls: 'badge-muted' };
          return `<span class="badge ${m.cls}">${esc(t.surfaceText)} · ${esc(t.testType)} (${esc(m.text)})</span>`;
        }).join('');

    const rels = p.relations || [];
    const entityById = Object.fromEntries(entities.map((e) => [e.entityId, e.surfaceText]));
    const testById = Object.fromEntries(tests.map((t, idx) => [`test:${idx}`, t]));
    $('relationList').innerHTML = rels.length === 0
      ? '<span class="muted">未识别显式语义关系</span>'
      : rels.map((r) => {
          const srcLabel = entityById[r.sourceEntityId] || r.sourceEntityId;
          let tgtLabel = entityById[r.targetEntityId] || r.targetEntityId;
          let phrase = r.evidencePhrase || '';
          const matchedTest = testById[r.targetEntityId];
          if (matchedTest) {
            const tm = TEST_STATUS_META[matchedTest.status] || { text: matchedTest.status };
            tgtLabel = matchedTest.surfaceText || matchedTest.testType;
            phrase = `${matchedTest.testType} · ${tm.text}`;
          } else if (r.targetEntityId === 'tests' && tests.length > 0) {
            tgtLabel = tests.map((t) => t.surfaceText || t.testType).join('、');
          }
          return `
          <div class="relation-row">
            <strong>${esc(srcLabel)}</strong>
            <span class="rel-arrow">${esc(r.relationType)}</span>
            <strong>${esc(tgtLabel)}</strong>
            <span class="muted">(${esc(phrase)})</span>
          </div>`;
        }).join('');

    const renderModList = (arr) => (arr && arr.length > 0)
      ? arr.map((x) => `<span class="badge badge-info">${esc(x)}</span>`).join(' ')
      : '<span class="muted">无</span>';

    $('modifierFlow').innerHTML = `
      <div class="flow-box">
        <div class="flow-box-title">解析阶段未映射修饰词</div>
        <div class="chip-list">${renderModList(p.unmappedModifiers)}</div>
      </div>
      <div class="flow-box">
        <div class="flow-box-title">索引消费后剩余</div>
        <div class="chip-list">${renderModList(res.unmappedModifiersInIndex)}</div>
      </div>
      <div class="flow-box">
        <div class="flow-box-title">国临 V2.0 后最终剩余</div>
        <div class="chip-list">${renderModList(res.unmappedModifiersFinal)}</div>
      </div>`;

    const missingEntries = Object.entries(p.missingDimensions || {});
    $('missingDimList').innerHTML = missingEntries.length === 0
      ? ''
      : missingEntries.map(([k, v]) => `<span class="badge badge-warn">缺失维度 ${esc(k)}: ${esc(v)}</span>`).join('');

    const msgs = [];
    (p.ambiguities || []).forEach((a) => msgs.push(`<div>⚠️ 歧义: ${esc(a)}</div>`));
    (p.parseWarnings || []).forEach((w) => msgs.push(`<div>ℹ️ 提示: ${esc(w)}</div>`));
    $('parseMessages').innerHTML = msgs.join('');
  }

  function renderCandidateGroups(res) {
    const list = $('candidateList');
    const allGroups = res.candidateGroups || [];
    const filtered = allGroups.filter((g) => {
      if (activeFilter === 'all') return true;
      const meta = DECISION_META[g.decisionStatus] || { filter: 'active' };
      return meta.filter === activeFilter;
    });

    if (filtered.length === 0) {
      list.innerHTML = `<div class="empty-state"><p>当前过滤条件下暂无候选编码组（总计 ${allGroups.length} 组）</p></div>`;
      return;
    }

    const posEvidences = ((res.parsedDiagnosis && res.parsedDiagnosis.testEvidences) || [])
      .filter((t) => t.status === 'PresentPositive');
    const allEvidences = (res.parsedDiagnosis && res.parsedDiagnosis.testEvidences) || [];

    const renderNodeFlowSlice = (ids, names, redirectsByFrom, subcategoryCode, secondaryCode, startIdx, endIdx, showLeafBadge) => {
      const nodes = [];
      for (let i = startIdx; i < endIdx; i++) {
        const sid = ids[i];
        const nm = names[i] || `#${sid}`;
        const isLeaf = showLeafBadge && i === ids.length - 1;
        if (i > startIdx) nodes.push('<span class="flow-arrow">──▶</span>');
        nodes.push(`
          <button type="button" class="tree-node-btn ${isLeaf ? 'is-leaf' : ''}" data-source-id="${sid}" title="点击查询节点 [${sid}] 完整树谱系与子节点">
            <span class="node-id-line">[${sid}] ${i === 0 ? '主导词' : (isLeaf ? '汇合落码节点' : `L${i}`)}</span>
            <span class="node-title-line">${esc(nm)}</span>
            ${isLeaf ? `<span class="node-code-line">${esc(subcategoryCode)}${secondaryCode ? ' / ' + esc(secondaryCode) : ''}</span>` : ''}
          </button>`);

        const redirs = redirectsByFrom[sid] || [];
        redirs.forEach((re) => {
          nodes.push(`<span class="flow-arrow">┄▶</span>`);
          nodes.push(`
            <button type="button" class="redirect-hop" ${re.toSourceId ? `data-source-id="${re.toSourceId}"` : ''} title="第一卷索引交叉转引 (${esc(re.redirectType)})">
              <span>${esc(re.redirectType)}: "${esc(re.targetText)}"</span>
              ${re.toSourceId ? `<span class="mono">[→${re.toSourceId}]</span>` : ''}
              ${re.externalTable ? `<span class="mono">[表:${esc(re.externalTable)}]</span>` : ''}
            </button>`);
        });
      }
      return nodes.join('');
    };

    const renderCardHtml = (g) => {
      const dm = DECISION_META[g.decisionStatus] || { text: g.decisionStatus, cls: 'badge-info' };
      const cardStateCls = g.decisionStatus === 'Rejected' || g.decisionStatus === 'RejectedByRule'
        ? 'cand-rejected'
        : (g.decisionStatus === 'Suspect' || g.decisionStatus === 'SemanticConflict' ? 'cand-suspect' : (g.rank === 1 ? 'cand-top' : ''));

      const conf = g.confidenceVector || {};
      const renderConf = (label, val) => {
        const pct = Math.max(0, Math.min(100, Math.round((Number(val) || 0) * 100)));
        return `<div class="conf-item" title="${label}: ${pct}%"><span>${label}</span><div class="conf-track"><div class="conf-fill" style="width:${pct}%"></div></div><span>${pct}%</span></div>`;
      };

      const notices = [];
      if (g.ruleValidation) {
        const rv = g.ruleValidation;
        const rCls = rv.status === 'Rejected' ? 'danger' : (rv.status === 'Pending' ? 'warn' : '');
        notices.push(`<div class="notice-pill ${rCls}"><strong>规则校验 [${esc(rv.status)}]：</strong>${(rv.messages || []).map(esc).join('；') || '无补充消息'} ${rv.matchedRuleCodes?.length ? `(${rv.matchedRuleCodes.map(esc).join(', ')})` : ''}</div>`);
      }
      if (g.specificityReview && g.specificityReview.triggered) {
        notices.push(`<div class="notice-pill warn"><strong>.9 / 特异度审查 [${esc(g.specificityReview.result)}]：</strong>${esc(g.specificityReview.message)} ${g.specificityReview.suggestedMoreSpecificCode ? `→ 建议细目: <code>${esc(g.specificityReview.suggestedMoreSpecificCode)}</code>` : ''}</div>`);
      }
      (g.externalTableHints || []).forEach((h) => notices.push(`<div class="notice-pill warn"><strong>外部专业表提示：</strong>${esc(h)}</div>`));
      (g.conditionWarnings || []).forEach((w) => notices.push(`<div class="notice-pill"><strong>路径条件提示：</strong>${esc(w)}</div>`));

      const pathsHtml = (g.pathEvidence || []).map((p) => {
        const sm = SEMANTIC_META[p.semanticStatus] || { text: p.semanticStatus, cls: 'badge-info' };
        const redirectsByFrom = {};
        (p.redirectChain || []).forEach((re) => {
          if (!redirectsByFrom[re.fromSourceId]) redirectsByFrom[re.fromSourceId] = [];
          redirectsByFrom[re.fromSourceId].push(re);
        });

        const ids = p.sourceIds || [];
        const names = (p.originalPathNames && p.originalPathNames.length === ids.length)
          ? p.originalPathNames
          : (p.pathNames || []);
        const hasConfirmJoin = ids.length >= 2 && (
          (p.consumedTokens || []).some((t) => t.startsWith('[确认状态链]')) ||
          (p.validationMessages || []).some((m) => m.includes('确认状态链路['))
        );

        let flowBodyHtml = '';
        if (hasConfirmJoin) {
          const diseaseFlow = renderNodeFlowSlice(ids, names, redirectsByFrom, g.subcategoryCode, g.secondaryCode, 0, ids.length - 1, false);
          const leafFlow = renderNodeFlowSlice(ids, names, redirectsByFrom, g.subcategoryCode, g.secondaryCode, ids.length - 1, ids.length, true);
          const evSteps = allEvidences.map((ev) => {
            const tm = TEST_STATUS_META[ev.status] || { text: ev.status };
            const statusCls = ev.status === 'PresentPositive' ? 'badge-success' : (ev.status === 'PresentNegative' ? 'badge-muted' : 'badge-warn');
            return `<span class="badge ${statusCls}">${esc(ev.surfaceText || ev.testType)}</span><span class="flow-arrow">──▶</span><span class="badge badge-info">${esc(ev.testType)} (${esc(tm.text)})</span>`;
          }).join(' ');
          flowBodyHtml = `
            <div class="dual-chain-box">
              <div class="chain-lane">
                <div class="chain-lane-label"><span class="badge badge-info">链① 疾病索引链路</span><span>沿真实索引树父子层级检索疾病与解剖部位</span></div>
                <div class="path-flow">${diseaseFlow}</div>
              </div>
              <div class="chain-lane confirm-lane">
                <div class="chain-lane-label"><span class="badge badge-success">链② 确认状态链路</span><span>检查/证实证据不强行虚构子树节点，按索引确认规则动态汇合</span></div>
                <div class="path-flow">${evSteps || '<span class="badge badge-success">确认状态已满足</span>'}</div>
              </div>
              <div class="chain-lane converge-lane">
                <div class="chain-lane-label"><span class="badge badge-violet">⇣ 双链汇合落码节点</span><span>疾病链与确认状态链在真实索引分支汇聚</span></div>
                <div class="path-flow">${leafFlow}</div>
              </div>
            </div>`;
        } else {
          let nodesHtml = renderNodeFlowSlice(ids, names, redirectsByFrom, g.subcategoryCode, g.secondaryCode, 0, ids.length, true);
          const renderedIds = new Set(ids);
          (p.redirectChain || []).filter((re) => !renderedIds.has(re.fromSourceId)).forEach((re) => {
            nodesHtml += `<span class="flow-arrow">┄▶</span><span class="redirect-hop" ${re.toSourceId ? `data-source-id="${re.toSourceId}"` : ''}>${esc(re.redirectType)}: "${esc(re.targetText)}"</span>`;
          });
          flowBodyHtml = `<div class="path-flow">${nodesHtml}</div>`;
          if (allEvidences.length > 0 && g.decisionStatus === 'PartialPathMatch') {
            flowBodyHtml += `<div class="confirm-pass-hint">提示：诊断包含检查证据（${allEvidences.map((e) => esc(e.surfaceText || e.testType)).join('、')}），本分支未提及证实，已自动让位于更特指的确认状态子路径。</div>`;
          } else if (allEvidences.length > 0 && p.semanticStatus !== 'Rejected') {
            flowBodyHtml += `<div class="confirm-pass-hint">确认状态链路（${allEvidences.map((e) => esc(e.surfaceText || e.testType)).join('、')}）作为独立决策属性透传至规则层与国临 V2.0。</div>`;
          }
        }

        return `
          <div class="path-card">
            <div class="path-card-head">
              <div>
                <span class="mono">${esc(p.pathId)}</span>
                <span class="badge badge-info">入口: ${esc(p.leadTerm)}</span>
                <span class="badge ${sm.cls}">${esc(sm.text)}</span>
              </div>
              <div class="chip-list">
                ${(p.consumedTokens || []).map((t) => `<span class="badge badge-muted">已消费: ${esc(t)}</span>`).join('')}
              </div>
            </div>
            ${flowBodyHtml}
            ${p.validationMessages && p.validationMessages.length ? `<div class="muted mt-8" style="font-size:12px;">校验说明: ${p.validationMessages.map(esc).join('；')}</div>` : ''}
          </div>`;
      }).join('');

      const clinicalRows = (g.clinicalV2Candidates || []).map((c) => {
        const cm = DECISION_META[c.inheritedDecisionStatus] || { text: c.inheritedDecisionStatus, cls: 'badge-muted' };
        return `
          <tr>
            <td class="mono"><strong>${esc(c.clinicalCode)}</strong></td>
            <td>${esc(c.diseaseName)}</td>
            <td><span class="badge badge-info">${esc(c.matchType)}</span></td>
            <td>${(c.consumedModifiers || []).length ? c.consumedModifiers.map((m) => `<span class="badge badge-muted">${esc(m)}</span>`).join(' ') : '<span class="muted">-</span>'}</td>
            <td><span class="badge ${cm.cls}">${esc(cm.text)}</span></td>
            <td>
              <button type="button" class="btn-adopt" data-subcat="${esc(g.subcategoryCode)}" data-clin="${esc(c.clinicalCode)}">选用复核</button>
            </td>
          </tr>`;
      }).join('');

      const isPrimaryBranch = (g.conditionWarnings || []).some((w) => w.startsWith('PrimarySubjectBranch:'));
      const isEtiologyBranch = (g.conditionWarnings || []).some((w) => w.startsWith('IndependentEtiologyBranch:'));
      const branchRoleBadge = isPrimaryBranch
        ? '<span class="badge badge-success">疾病主体分支</span>'
        : (isEtiologyBranch ? '<span class="badge badge-warn">独立病因分支（隔离保留·禁止自动合并）</span>' : '');

      return `
        <article class="cand-card ${cardStateCls}">
          <div class="cand-head">
            <div class="cand-code-group">
              <span class="rank-num">#${g.rank}</span>
              <span class="icd-code-badge">${esc(g.subcategoryCode)}${g.isDaggerStar ? '†' : ''}</span>
              ${g.secondaryCode ? `<span class="icd-secondary">+ ${esc(g.secondaryCode)}${String(g.secondaryCode).endsWith('*') ? '' : '*'}</span>` : ''}
              ${g.codeMatchKind === 'DaggerStarPair' ? '<span class="badge badge-info">关联双重编码 (病因† + 表现*)</span>' : ''}
              ${branchRoleBadge}
              <span class="badge ${dm.cls}">${esc(g.decisionStatus)} (${esc(dm.text)})</span>
              <span class="badge badge-violet">桶 B${g.bucketRank} · ${g.supportingPathCount} 条路径支撑</span>
              ${g.isIncomplete ? '<span class="badge badge-warn">未完整类目</span>' : ''}
            </div>
            <div class="conf-bars">
              ${renderConf('解析', conf.parseConfidence)}
              ${renderConf('主导词', conf.leadTermConfidence)}
              ${renderConf('树路径', conf.pathMatchConfidence)}
              ${renderConf('临床2.0', conf.clinicalDrillDownConfidence)}
            </div>
          </div>

          <div class="cand-notices">${notices.join('')}</div>

          <div class="paths-section">
            <div class="subblock-title">第一卷索引支撑链路（点击节点或转引查看详情）</div>
            ${pathsHtml}
          </div>

          <div class="clinical-table-wrap">
            <div class="subblock-title">Stage 2 国临 V2.0 落码推荐 (${(g.clinicalV2Candidates || []).length})</div>
            ${clinicalRows ? `
              <table class="clinical-table">
                <thead>
                  <tr><th>国临编码</th><th>临床标准名称</th><th>下钻模式</th><th>已消费修饰词</th><th>状态</th><th>操作</th></tr>
                </thead>
                <tbody>${clinicalRows}</tbody>
              </table>` : '<div class="muted" style="font-size:12.5px;">当前亚目未下钻出国临 V2.0 细码（可能为硬排除项、缺失 6 位对照或未开启下钻）</div>'}
            ${(() => {
              const cat3 = (g.subcategoryCode || '').slice(0, 3);
              const crossMatches = (res.clinicalCrossCheckAlerts || []).filter((a) =>
                a.alertType === 'CrossCategoryExactClinicalTerm' && a.category3Prefix === cat3);
              if (crossMatches.length === 0) return '';
              return crossMatches.map((a) => `
                <div class="crosscheck-card">
                  <div class="crosscheck-head">
                    <span class="badge badge-violet">国临 V2.0 跨亚目同名精确词条对照</span>
                    <span class="muted">严守 WHO 第三卷索引主结论（${esc(g.subcategoryCode)}），下方国临码供临床核验参照：</span>
                  </div>
                  <div class="crosscheck-body">
                    <code>${esc(a.suggestedSubcategory)}</code> / <strong>${esc(a.suggestedClinicalCode)}</strong>（${esc(a.suggestedDiseaseName)}）
                  </div>
                </div>`).join('');
            })()}
          </div>
        </article>`;
    };

    const primaryGroups = filtered.filter((g) => g.decisionStatus !== 'PartialPathMatch');
    const degradedGroups = filtered.filter((g) => g.decisionStatus === 'PartialPathMatch');

    if (activeFilter !== 'suspect' && primaryGroups.length > 0 && degradedGroups.length > 0) {
      const degradedCodes = degradedGroups.map((d) => d.subcategoryCode).join(', ');
      list.innerHTML = primaryGroups.map(renderCardHtml).join('') + `
        <details class="alt-collapse">
          <summary>已降级的未证实父码 / 备选参考 (${degradedGroups.length} 组：${esc(degradedCodes)}) — 点击展开追溯</summary>
          <div class="alt-collapse-body">
            ${degradedGroups.map(renderCardHtml).join('')}
          </div>
        </details>`;
    } else {
      list.innerHTML = filtered.map(renderCardHtml).join('');
    }

    // 绑定节点弹窗和选用按钮
    list.querySelectorAll('[data-source-id]').forEach((btn) => {
      btn.addEventListener('click', () => openNodeModal(btn.dataset.sourceId));
    });
    list.querySelectorAll('.btn-adopt').forEach((btn) => {
      btn.addEventListener('click', () => {
        $('revAfterSubcat').value = btn.dataset.subcat || '';
        $('revAfterClinical').value = btn.dataset.clin || '';
        $('revAction').value = 'Confirm';
        $('reviewPanel').scrollIntoView({ behavior: 'smooth' });
      });
    });
  }

  async function openNodeModal(sourceId) {
    if (!sourceId) return;
    $('nodeModal').classList.remove('hidden');
    $('nodeModalTitle').textContent = `索引节点 [${sourceId}] 结构与谱系`;
    $('nodeModalSub').textContent = `GET /api/v1/icd/index/nodes/${sourceId}/path & /children`;
    $('nodeModalBody').innerHTML = '<div class="muted">正在从内存索引快照加载节点信息...</div>';

    try {
      const [pathInfo, children] = await Promise.all([
        apiFetch(`/api/v1/icd/index/nodes/${sourceId}/path`),
        apiFetch(`/api/v1/icd/index/nodes/${sourceId}/children`)
      ]);

      const chain = pathInfo.chainFromRoot || [];
      const redirs = pathInfo.redirectEdges || [];
      const tags = pathInfo.semanticTags || [];

      const lineageHtml = chain.map((n, idx) => `
        <div class="lineage-step ${Number(n.sourceId) === Number(sourceId) ? 'current' : ''}" data-jump-id="${n.sourceId}">
          <div>
            <span class="mono muted">L${n.level} [${n.sourceId}]</span>
            <strong style="margin-left:6px;">${esc(n.cleanNameZh)}</strong>
            ${n.originalNameEn ? `<span class="muted" style="margin-left:6px;">(${esc(n.originalNameEn)})</span>` : ''}
            <span class="badge badge-muted" style="margin-left:6px;">${esc(n.nodeType)}</span>
          </div>
          <div>
            ${n.rawCode ? `<span class="badge badge-info mono">${esc(n.rawCode)}</span>` : ''}
            ${idx === chain.length - 1 ? '<span class="badge badge-success">当前节点</span>' : ''}
          </div>
        </div>`).join('');

      const redirHtml = redirs.length === 0 ? '<div class="muted">无出向转引边</div>' : redirs.map((r) => `
        <div class="relation-row">
          <span class="badge badge-warn">${esc(r.redirectType)}</span>
          <span>目标文本: <strong>${esc(r.rawTargetText || '-')}</strong></span>
          <span class="badge badge-muted">${esc(r.resolutionStatus || r.targetKind || '')}</span>
          ${r.targetSourceId ? `<button type="button" class="btn btn-ghost btn-sm" data-jump-id="${r.targetSourceId}">跳转至目标 [${r.targetSourceId}]</button>` : ''}
          ${r.targetExternalTable ? `<span class="badge badge-info">专业表: ${esc(r.targetExternalTable)}</span>` : ''}
        </div>`).join('');

      const tagsHtml = tags.length === 0 ? '<span class="muted">无预标语义标签</span>' : tags.map((t) =>
        `<span class="badge badge-violet">${esc(t.tagCategory)}: ${esc(t.tagValue)} (${esc(t.triggerSource)})</span>`
      ).join(' ');

      const childrenHtml = children.length === 0 ? '<div class="muted">该节点为叶节点，无下级子节点</div>' : `
        <div class="children-grid">
          ${children.map((ch) => `
            <button type="button" class="child-card" data-jump-id="${ch.sourceId}">
              <div class="node-id-line">[${ch.sourceId}] Level ${ch.level} · ${esc(ch.nodeType)}</div>
              <div class="node-title-line">${esc(ch.cleanNameZh)}</div>
              ${ch.rawCode ? `<div class="node-code-line">${esc(ch.rawCode)}</div>` : ''}
            </button>`).join('')}
        </div>`;

      $('nodeModalBody').innerHTML = `
        <div class="subblock">
          <div class="subblock-title">从第 1 卷主导词根节点到本节点的完整谱系 (${chain.length} 级)</div>
          <div class="lineage-list">${lineageHtml}</div>
        </div>
        <div class="subblock">
          <div class="subblock-title">结构化语义标签</div>
          <div class="chip-list">${tagsHtml}</div>
        </div>
        <div class="subblock">
          <div class="subblock-title">交叉转引边 (See / SeeAlso / ExternalTable)</div>
          <div class="relation-list">${redirHtml}</div>
        </div>
        <div class="subblock">
          <div class="subblock-title">直接下级子节点 (${children.length})</div>
          ${childrenHtml}
        </div>`;

      $('nodeModalBody').querySelectorAll('[data-jump-id]').forEach((el) => {
        el.addEventListener('click', () => openNodeModal(el.dataset.jumpId));
      });
    } catch (err) {
      $('nodeModalBody').innerHTML = `<div class="alert-banner alert-danger">节点查询失败：${esc(err.message)}</div>`;
    }
  }

  function prefillReviewForm(res) {
    const top = (res.candidateGroups || [])[0];
    const topClin = top && top.clinicalV2Candidates && top.clinicalV2Candidates[0];
    $('revBeforeSubcat').value = top ? top.subcategoryCode : '';
    $('revAfterSubcat').value = top ? top.subcategoryCode : '';
    $('revBeforeClinical').value = topClin ? topClin.clinicalCode : '';
    $('revAfterClinical').value = topClin ? topClin.clinicalCode : '';

    const ids = new Set();
    if (top && top.pathEvidence) {
      top.pathEvidence.forEach((p) => {
        (p.sourceIds || []).forEach((id) => ids.add(id));
        (p.redirectChain || []).forEach((re) => {
          if (re.toSourceId) ids.add(re.toSourceId);
        });
      });
    }
    $('revSourceIds').value = Array.from(ids).join(', ');
    $('revRationale').value = '';
    $('reviewSubmitFeedback').textContent = '';
  }

  async function submitReview(e) {
    e.preventDefault();
    if (!lastResponse) return;
    const fb = $('reviewSubmitFeedback');
    fb.textContent = '正在提交复核记录...';
    fb.style.color = '#475569';

    const sourceIdsStr = $('revSourceIds').value.trim();

    const payload = {
      matchAuditId: lastResponse.matchId,
      reviewAction: $('revAction').value,
      beforeSubcatCode: $('revBeforeSubcat').value.trim() || null,
      afterSubcatCode: $('revAfterSubcat').value.trim() || null,
      beforeClinicalCode: $('revBeforeClinical').value.trim() || null,
      afterClinicalCode: $('revAfterClinical').value.trim() || null,
      affectedSourceIds: sourceIdsStr || null,
      reviewerName: $('revReviewer').value.trim() || 'DemoCoder',
      rationale: $('revRationale').value.trim() || '工作台人工确认提交',
      usedForCorpusExport: $('revExportCorpus').checked
    };

    try {
      const saved = await apiFetch('/api/v1/icd/review', {
        method: 'POST',
        body: JSON.stringify(payload)
      });
      fb.textContent = `复核记录已入库！ReviewId=${saved.id} (${saved.reviewAction})`;
      fb.style.color = '#15803d';
      await loadReviewHistory(lastResponse.matchId);
    } catch (err) {
      fb.textContent = `提交失败：${err.message}`;
      fb.style.color = '#b91c1c';
    }
  }

  async function loadReviewHistory(matchId) {
    if (!matchId) return;
    const container = $('reviewHistoryList');
    try {
      const items = await apiFetch(`/api/v1/icd/review/${matchId}`);
      if (!items || items.length === 0) {
        container.innerHTML = '<div class="muted">当前 MatchId 暂无复核记录</div>';
        return;
      }
      container.innerHTML = items.map((r) => `
        <div class="history-item">
          <div style="display:flex;justify-content:space-between;gap:6px;">
            <span class="badge badge-info">${esc(r.reviewAction)}</span>
            <span class="muted mono">${esc(r.reviewedAt)}</span>
          </div>
          <div class="mt-8">
            亚目: <code>${esc(r.beforeSubcatCode || '-')}</code> → <code>${esc(r.afterSubcatCode || '-')}</code>
            | 国临: <code>${esc(r.beforeClinicalCode || '-')}</code> → <code>${esc(r.afterClinicalCode || '-')}</code>
          </div>
          <div class="muted">复核人: ${esc(r.reviewerName)} ${r.rationale ? `· 依据: ${esc(r.rationale)}` : ''}</div>
        </div>`).join('');
    } catch (err) {
      container.innerHTML = `<div class="muted">复核历史加载失败: ${esc(err.message)}</div>`;
    }
  }

  async function runIndexSearch(e) {
    e.preventDefault();
    const kw = $('indexSearchInput').value.trim();
    if (!kw) return;
    const box = $('indexSearchResults');
    box.innerHTML = '<div class="muted">检索中...</div>';
    try {
      const nodes = await apiFetch(`/api/v1/icd/index/search?keyword=${encodeURIComponent(kw)}&limit=25`);
      if (!nodes || nodes.length === 0) {
        box.innerHTML = '<div class="muted">未找到匹配的索引节点</div>';
        return;
      }
      box.innerHTML = `<div class="children-grid">${nodes.map((n) => `
        <button type="button" class="child-card" data-jump-id="${n.sourceId}">
          <div class="node-id-line">[${n.sourceId}] Level ${n.level} · ${esc(n.nodeType)}</div>
          <div class="node-title-line">${esc(n.cleanNameZh)}</div>
          ${n.rawCode ? `<div class="node-code-line">${esc(n.rawCode)}</div>` : ''}
        </button>`).join('')}</div>`;
      box.querySelectorAll('[data-jump-id]').forEach((el) => {
        el.addEventListener('click', () => {
          $('searchModal').classList.add('hidden');
          openNodeModal(el.dataset.jumpId);
        });
      });
    } catch (err) {
      box.innerHTML = `<div class="alert-banner alert-danger">搜索失败: ${esc(err.message)}</div>`;
    }
  }

  function bindEvents() {
    $('matchForm').addEventListener('submit', (e) => {
      e.preventDefault();
      runMatch();
    });

    $('bucketFilter').querySelectorAll('.filter-btn').forEach((btn) => {
      btn.addEventListener('click', () => {
        $('bucketFilter').querySelectorAll('.filter-btn').forEach((b) => b.classList.remove('active'));
        btn.classList.add('active');
        activeFilter = btn.dataset.filter;
        if (lastResponse) renderCandidateGroups(lastResponse);
      });
    });

    $('reviewForm').addEventListener('submit', submitReview);
    $('btnRefreshReviews').addEventListener('click', () => lastResponse && loadReviewHistory(lastResponse.matchId));

    $('btnOpenSearch').addEventListener('click', () => {
      $('searchModal').classList.remove('hidden');
      $('indexSearchInput').focus();
    });
    $('indexSearchForm').addEventListener('submit', runIndexSearch);

    $('btnToggleJson').addEventListener('click', () => {
      if (!lastResponse) return;
      $('rawJsonPre').textContent = JSON.stringify(lastResponse, null, 2);
      $('jsonModal').classList.remove('hidden');
    });

    $('btnCopyJson').addEventListener('click', async () => {
      if (!lastResponse) return;
      await navigator.clipboard.writeText(JSON.stringify(lastResponse, null, 2));
      $('btnCopyJson').textContent = '已复制';
      setTimeout(() => { $('btnCopyJson').textContent = '复制 JSON'; }, 1500);
    });

    document.querySelectorAll('[data-close]').forEach((el) => {
      el.addEventListener('click', () => $(el.dataset.close).classList.add('hidden'));
    });
  }

  document.addEventListener('DOMContentLoaded', () => {
    renderPresets();
    bindEvents();
    loadSystemStatus();
  });
})();
