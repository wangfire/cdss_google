(() => {
  'use strict';

  const PRESETS = [
    {
      id: 'SYN-CONVERT-01',
      label: '① 改行 + 正文独有活检',
      text:
`手术日期：2026-03-10
手术名称：腹腔镜下胆囊切除术
术前诊断：慢性结石性胆囊炎
手术经过：
患者取仰卧位，全麻生效后常规建立气腹，置入腹腔镜探查，见胆囊壁明显增厚且与十二指肠及肝门部致密粘连，Calot三角解剖不清，遂中转开腹，改行开腹胆囊部分切除术，电灼残留胆囊黏膜并彻底止血。
探查肝脏右叶表面见直径约1.2cm灰白色结节，另行肝楔形活检术，标本送快速冰冻病理。
术中出血约80ml，清点器械敷料无误，逐层关腹，术毕安返病房。`
    },
    {
      id: 'SYN-MULTISESSION-02',
      label: '② 同住院两次手术（多场次）',
      text:
`第一次手术记录
手术日期：2026-03-01
手术名称：腹腔镜下阑尾切除术
手术经过：
全麻下常规建立三孔腹腔镜，探查见阑尾充血水肿伴化脓，分离阑尾系膜并结扎，行腹腔镜下阑尾切除术，冲洗盆腔并置引流管，关腹结束。

第二次手术记录
手术日期：2026-03-06
手术名称：腹腔镜下腹腔脓肿切开引流术
手术经过：
因术后右下腹积液感染，再次全麻下行腹腔镜下腹腔脓肿切开引流术，吸净脓液约150ml，生理盐水反复冲洗后留置双套管引流。`
    },
    {
      id: 'SYN-CONTEXT-03',
      label: '③ 含既往史 + 拟行计划对照',
      text:
`手术日期：2026-03-18
既往手术史：2018年曾行甲状腺次全切除术。
术前拟行方案：拟行腹腔镜下右半结肠切除术。
手术经过：
全麻后取平卧位，建立气腹后行腹腔镜腹腔探查，见升结肠肿物局部活动度可，无远处转移，遂按计划行腹腔镜下右半结肠切除术并回肠横结肠侧侧吻合。
术中常规电凝止血、生理盐水冲洗腹腔并清点敷料，未行肝转移灶切除，逐层缝合切口。`
    }
  ];

  const EXECUTION_STATUS_MAP = {
    Performed: { label: '已实施', cls: 'badge-ok' },
    PartiallyPerformed: { label: '部分实施', cls: 'badge-info' },
    AbortedAfterPartial: { label: '部分后中止', cls: 'badge-warn' },
    Superseded: { label: '已改行替代', cls: 'badge-warn' },
    NotPerformed: { label: '未实施', cls: 'badge-muted' },
    Planned: { label: '仅拟行计划', cls: 'badge-muted' },
    Historical: { label: '既往手术史', cls: 'badge-muted' },
    Uncertain: { label: '实施状态存疑', cls: 'badge-warn' }
  };

  const INDEPENDENCE_MAP = {
    Independent: { label: '独立手术', cls: 'badge-info' },
    AuxiliaryStep: { label: '辅助步骤', cls: 'badge-muted' },
    ComponentStep: { label: '常规步骤', cls: 'badge-muted' },
    Repeated: { label: '重复实施', cls: 'badge-purple' },
    Uncertain: { label: '独立性存疑', cls: 'badge-warn' }
  };

  const MATCH_STATUS_MAP = {
    ExactMatch: { label: '唯一精确命中 (ExactMatch)', cls: 'badge-ok' },
    MultiCandidate: { label: '多候选待选 (MultiCandidate)', cls: 'badge-warn' },
    PartialMatch: { label: '部分路径匹配 (PartialMatch)', cls: 'badge-warn' },
    Unmatched: { label: '未命中 (Unmatched)', cls: 'badge-err' },
    SearchIncomplete: { label: '检索触顶未完 (SearchIncomplete)', cls: 'badge-err' },
    ReviewRequired: { label: '需人工复核 (ReviewRequired)', cls: 'badge-purple' },
    OmittedByIndexRule: { label: '索引省略码规则 (OmittedByIndexRule)', cls: 'badge-muted' }
  };

  const LATERALITY_MAP = {
    Unspecified: '未指明',
    Left: '左侧',
    Right: '右侧',
    Bilateral: '双侧',
    Midline: '正中/中线',
    NotApplicable: '不适用'
  };

  const TEMPORAL_MAP = {
    CurrentProcedure: '本次手术',
    HistoricalProcedure: '既往史',
    PreoperativePlan: '术前计划',
    PostoperativeCare: '术后处理',
    Uncertain: '时间存疑'
  };

  const SOURCE_KIND_MAP = {
    DirectEvidence: '直接证据',
    ApprovedAlias: '核准词证别名',
    ClosedSetAlignment: '受控闭集对齐',
    StructuralContext: '结构上下文',
    ReferralTraversal: '索引转引穿透'
  };

  const DEGRADE_REASON_MAP = {
    Timeout: '本地模型响应超时',
    EndpointUnavailable: '本地模型端点不可达',
    CircuitOpen: '连续失败已触发熔断保护',
    InvalidSchema: '模型输出未通过严格 JSON Schema 校验',
    LowGroundingRate: '模型引用原文反查通过率过低（防幻觉触发降级）',
    ConcurrencyRejected: '模型并发队列已满'
  };

  const state = {
    allowAiAssist: true,
    isRunning: false,
    abortController: null,
    timerId: null,
    startTime: 0,
    lastRecordText: '',
    lastResponse: null,
    activeFilter: 'all',
    focusedFactId: null,
    focusedEvidenceId: null,
    statusInfo: null
  };

  const $ = (id) => document.getElementById(id);

  function escapeHtml(str) {
    if (str === null || str === undefined) return '';
    return String(str)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function formatPercent(val) {
    if (typeof val !== 'number' || Number.isNaN(val)) return '-';
    return `${(val * 100).toFixed(0)}%`;
  }

  function isPerformedStatus(status) {
    return status === 'Performed' || status === 'PartiallyPerformed' || status === 'AbortedAfterPartial';
  }

  function initPresets() {
    const container = $('cm3PresetList');
    container.innerHTML = PRESETS.map((p, idx) =>
      `<button type="button" class="preset-chip" data-preset="${idx}">${escapeHtml(p.label)}</button>`
    ).join('');

    container.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-preset]');
      if (!btn) return;
      const preset = PRESETS[Number(btn.dataset.preset)];
      if (!preset) return;
      $('recordIdInput').value = preset.id;
      $('recordTextInput').value = preset.text;
      updateCharCount();
      switchSourceTab('edit');
    });

    // 默认预填第一个典型合成样例，方便打开即点即看
    $('recordIdInput').value = PRESETS[0].id;
    $('recordTextInput').value = PRESETS[0].text;
    updateCharCount();
  }

  function updateCharCount() {
    const len = $('recordTextInput').value.length;
    $('charCountLabel').textContent = `${len} 字符（UTF-16）`;
  }

  async function loadStatus() {
    const snapBadge = $('cm3SnapshotBadge');
    const ollamaBadge = $('cm3OllamaBadge');
    try {
      const resp = await fetch('/api/v1/cm3/status');
      if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
      const data = await resp.json();
      state.statusInfo = data;

      if (data.snapshotAvailable) {
        const srcTag = data.snapshotSource === 'Database' ? 'DB' : 'File';
        snapBadge.className = 'status-pill status-ok';
        snapBadge.innerHTML = `<span class="dot"></span><span>CM3 快照就绪 (${srcTag}) · ${data.nodeCount.toLocaleString()} 节点 / ${data.directiveCount.toLocaleString()} 指引</span>`;
        snapBadge.title = `来源: ${data.snapshotSource}\n版本: ${data.versionId}\n工作簿: ${data.fileName} (${data.sheetName})\nSHA-256: ${data.sha256}`;
      } else {
        snapBadge.className = 'status-pill status-err';
        snapBadge.innerHTML = `<span class="dot"></span><span>CM3 快照未就绪</span>`;
        snapBadge.title = data.unavailableReason || '未知原因';
      }

      if (!data.aiConfiguredEnabled) {
        ollamaBadge.className = 'status-pill status-neutral';
        ollamaBadge.innerHTML = `<span class="dot"></span><span>服务端未启用 AI</span>`;
      } else if (data.ollamaReachable) {
        ollamaBadge.className = 'status-pill status-ok';
        ollamaBadge.innerHTML = `<span class="dot"></span><span>${escapeHtml(data.ollamaProbeMessage || data.aiModel)}</span>`;
        ollamaBadge.title = `端点: ${data.aiEndpoint}\n模型: ${data.aiModel}\n禁止外网: ${!data.allowExternalEndpoint}`;
      } else {
        ollamaBadge.className = 'status-pill status-warn';
        ollamaBadge.innerHTML = `<span class="dot"></span><span>本地模型离线（可降级确定性运行）</span>`;
        ollamaBadge.title = data.ollamaProbeMessage || 'Ollama 未启动';
      }
    } catch (err) {
      snapBadge.className = 'status-pill status-err';
      snapBadge.innerHTML = `<span class="dot"></span><span>API 连接失败</span>`;
      ollamaBadge.className = 'status-pill status-neutral';
      ollamaBadge.innerHTML = `<span class="dot"></span><span>模型状态未知</span>`;
    }
  }

  function setMode(allowAi) {
    state.allowAiAssist = allowAi;
    $('btnModeAi').classList.toggle('active', allowAi);
    $('btnModeDet').classList.toggle('active', !allowAi);
    $('modeHint').textContent = allowAi
      ? '由本机受控模型抽取独立事实并强制原文反查，索引路径与四级定级全由确定性引擎裁决'
      : '完全零模型离线毫秒级运行：仅使用确定性规则抽取与全量 CM3 索引树/转引图推理';
  }

  function switchSourceTab(tab) {
    const isEdit = tab === 'edit';
    $('tabEditSource').classList.toggle('active', isEdit);
    $('tabHighlightSource').classList.toggle('active', !isEdit);
    $('sourceEditPane').classList.toggle('hidden', !isEdit);
    $('sourceHighlightPane').classList.toggle('hidden', isEdit);
  }

  function setRunningUi(running) {
    state.isRunning = running;
    $('btnRunCm3').disabled = running;
    $('btnRunCm3').textContent = running ? '解析中...' : '开始解析手术记录';
    $('btnCancelCm3').classList.toggle('hidden', !running);
    $('progressBarBox').classList.toggle('hidden', !running);

    if (running) {
      state.startTime = performance.now();
      $('progressElapsed').textContent = '0.0s';
      state.timerId = window.setInterval(() => {
        const sec = ((performance.now() - state.startTime) / 1000).toFixed(1);
        $('progressElapsed').textContent = `${sec}s`;
      }, 100);
    } else if (state.timerId !== null) {
      window.clearInterval(state.timerId);
      state.timerId = null;
    }
  }

  function showAlerts(alerts) {
    const box = $('cm3AlertBox');
    if (!alerts || alerts.length === 0) {
      box.classList.add('hidden');
      box.innerHTML = '';
      return;
    }
    box.classList.remove('hidden');
    box.innerHTML = alerts.map((a) =>
      `<div class="alert alert-${a.level}"><strong>${escapeHtml(a.title)}</strong><span>${escapeHtml(a.body)}</span></div>`
    ).join('');
  }

  async function runCm3Stream() {
    const recordText = $('recordTextInput').value;
    if (!recordText || !recordText.trim()) {
      showAlerts([{ level: 'warn', title: '请输入手术记录：', body: '文本框为空，可点击上方合成样例快速填充。' }]);
      return;
    }

    if (state.abortController) {
      state.abortController.abort();
    }
    state.abortController = new AbortController();
    state.lastRecordText = recordText;
    state.focusedFactId = null;
    state.focusedEvidenceId = null;
    showAlerts([]);
    setRunningUi(true);
    $('progressStageText').textContent = '已发送请求，等待双引擎启动...';
    $('progressSubText').textContent = state.allowAiAssist
      ? '混合模式会调用本机 Qwen 7B 进行独立动作抽取，随后执行原文反查与确定性 CM3 索引推理'
      : '纯确定性离线模式执行中...';

    const payload = {
      recordText,
      recordId: $('recordIdInput').value.trim() || null,
      allowAiAssist: state.allowAiAssist
    };

    try {
      const resp = await fetch('/api/v1/cm3/match/stream', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Accept: 'text/event-stream' },
        body: JSON.stringify(payload),
        signal: state.abortController.signal
      });

      if (!resp.ok) {
        let errText = `HTTP ${resp.status}`;
        try {
          const errJson = await resp.json();
          if (errJson && errJson.error) errText = errJson.error;
        } catch { /* ignore */ }
        throw new Error(errText);
      }

      if (!resp.body) {
        throw new Error('浏览器不支持流式响应，请升级浏览器。');
      }

      const reader = resp.body.getReader();
      const decoder = new TextDecoder('utf-8');
      let buffer = '';
      let completedPayload = null;

      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        buffer += decoder.decode(value, { stream: true });

        // 解析 SSE 事件帧（同时兼容 \r\n\r\n 与 \n\n）
        let sepIndex;
        while ((sepIndex = findSseBoundary(buffer)) !== -1) {
          const frame = buffer.slice(0, sepIndex.index);
          buffer = buffer.slice(sepIndex.index + sepIndex.length);
          const parsed = parseSseFrame(frame);
          if (!parsed) continue;

          if (parsed.event === 'progress') {
            $('progressStageText').textContent = parsed.data.message || parsed.data.stage;
            if (parsed.data.totalFacts != null) {
              const cur = parsed.data.factIndex ? `当前第 ${parsed.data.factIndex}/${parsed.data.totalFacts} 条` : `共 ${parsed.data.totalFacts} 条事实`;
              $('progressSubText').textContent = `场次数：${parsed.data.sessionCount ?? '-'} · ${cur}`;
            }
          } else if (parsed.event === 'completed') {
            completedPayload = parsed.data;
          } else if (parsed.event === 'error') {
            throw new Error(parsed.data?.error || '服务端执行失败');
          }
        }
      }

      if (!completedPayload) {
        throw new Error('流式连接已关闭，但未收到最终结果。');
      }

      state.lastResponse = completedPayload;
      renderAllResults(recordText, completedPayload);
      $('tabHighlightSource').disabled = false;
      $('btnToggleCm3Json').disabled = false;
      switchSourceTab('highlight');
    } catch (err) {
      if (err.name === 'AbortError') {
        showAlerts([{ level: 'warn', title: '已取消本次解析：', body: '请求已中止，您可以修改手术记录或切换模式后重试。' }]);
      } else {
        showAlerts([{ level: 'err', title: '解析失败：', body: err.message || String(err) }]);
      }
    } finally {
      setRunningUi(false);
      state.abortController = null;
    }
  }

  function findSseBoundary(buf) {
    const idxLF = buf.indexOf('\n\n');
    const idxCRLF = buf.indexOf('\r\n\r\n');
    if (idxLF === -1 && idxCRLF === -1) return -1;
    if (idxLF !== -1 && (idxCRLF === -1 || idxLF < idxCRLF)) return { index: idxLF, length: 2 };
    return { index: idxCRLF, length: 4 };
  }

  function parseSseFrame(frame) {
    const lines = frame.split(/\r?\n/);
    let event = 'message';
    const dataLines = [];
    for (const line of lines) {
      if (line.startsWith('event:')) event = line.slice(6).trim();
      else if (line.startsWith('data:')) dataLines.push(line.slice(5).trimStart());
    }
    if (dataLines.length === 0) return null;
    try {
      return { event, data: JSON.parse(dataLines.join('\n')) };
    } catch {
      return null;
    }
  }

  function renderAllResults(recordText, apiResp) {
    const run = apiResp.result;
    const ext = run.extraction;
    const matches = run.matchResults || [];

    // 1. 摘要条
    $('cm3SummaryStrip').classList.remove('hidden');
    $('sumSessionFact').textContent = `${ext.sessions.length} 场次 / ${ext.facts.length} 条事实`;

    const exactCount = matches.filter((m) => m.status === 'ExactMatch').length;
    const ambCount = matches.filter((m) => m.status === 'MultiCandidate' || m.status === 'PartialMatch' || m.status === 'ReviewRequired').length;
    $('sumExactCount').textContent = `${exactCount} 条`;
    $('sumAmbiguousCount').textContent = `${ambCount} 条`;
    $('sumGroundingRate').textContent = formatPercent(ext.evidenceGroundingRate);
    $('sumRejectedQuotes').textContent = `${ext.rejectedUnverifiedQuoteCount} 条`;
    $('sumCm3Elapsed').textContent = `${apiResp.elapsedMs} ms`;

    const aiBadge = $('sumAiState');
    if (!apiResp.requestedAiAssist) {
      aiBadge.className = 'badge badge-muted';
      aiBadge.textContent = '纯确定性模式';
    } else if (run.aiDegraded) {
      aiBadge.className = 'badge badge-warn';
      aiBadge.textContent = `已降级 (${run.degradeReason || 'Degraded'})`;
    } else {
      aiBadge.className = 'badge badge-ok';
      aiBadge.textContent = `本地模型协同 (${apiResp.aiModel || 'AI'})`;
    }

    // 2. 全局警示
    const alerts = [];
    if (run.aiDegraded) {
      const reasonText = DEGRADE_REASON_MAP[run.degradeReason] || run.degradeReason || '未知原因';
      alerts.push({
        level: 'warn',
        title: 'AI 协同已自动优雅降级为确定性模式：',
        body: `${reasonText}。当前结果为确定性抽取 + 完整 CM3 索引推理输出，仍可安全核对。`
      });
    }
    if (ext.rejectedUnverifiedQuoteCount > 0) {
      alerts.push({
        level: 'warn',
        title: `反幻觉校验拦截了 ${ext.rejectedUnverifiedQuoteCount} 条未在原文中找到的引用：`,
        body: '这些引用已被禁止进入索引推理阶段，请对照原文复核。'
      });
    }
    const incompleteMatches = matches.filter((m) => !m.searchCompleted);
    if (incompleteMatches.length > 0) {
      alerts.push({
        level: 'err',
        title: `有 ${incompleteMatches.length} 条事实触发搜索上限保护（SearchCompleted=false）：`,
        body: '为防止误判唯一匹配，已降级为 SearchIncomplete，请展开详情核对。'
      });
    }
    showAlerts(alerts);

    // 3. 左栏原文高亮视图
    renderHighlightedSource(recordText, ext);

    // 4. 右栏双引擎结果卡片
    renderSessionFactCards(run);

    // 5. 底部轻量人工核对与导出区
    renderReviewSection(run);

    // 6. 原始 JSON
    $('cm3RawJsonPre').textContent = JSON.stringify(apiResp, null, 2);
  }

  function renderHighlightedSource(recordText, ext) {
    const container = $('highlightedRecordView');
    const sessions = ext.sessions || [];
    const evidences = ext.evidences || [];

    if (sessions.length === 0) {
      container.innerHTML = `<div class="doc-session-body">${escapeHtml(recordText)}</div>`;
      return;
    }

    const htmlParts = sessions.map((session) => {
      const sStart = session.start;
      const sEnd = Math.min(recordText.length, session.start + session.length);
      const sessionEvs = evidences.filter((ev) =>
        ev.start !== null && ev.start !== undefined &&
        ev.length !== null && ev.length !== undefined &&
        ev.length > 0 &&
        ev.start >= sStart &&
        ev.start + ev.length <= sEnd
      );

      const bodyHtml = renderSegmentedSpans(recordText, sStart, sEnd, sessionEvs);
      const uncertainBadge = session.boundaryUncertain
        ? `<span class="badge badge-warn">场次边界存疑</span>`
        : `<span class="badge badge-ok">独立场次</span>`;
      const dateTag = session.sessionDateTime ? `<span class="mono">日期：${escapeHtml(session.sessionDateTime)}</span>` : '';

      return `
        <div class="doc-session-block ${session.boundaryUncertain ? 'uncertain' : ''}" data-session-id="${escapeHtml(session.sessionId)}">
          <div class="doc-session-head">
            <div><strong>场次 ${session.sessionIndex || 1} (${escapeHtml(session.sessionId)})</strong> ${dateTag}</div>
            <div><span class="mono">[${sStart}, ${sEnd})</span> ${uncertainBadge}</div>
          </div>
          <div class="doc-session-body">${bodyHtml}</div>
        </div>`;
    });

    container.innerHTML = htmlParts.join('');
  }

  function renderSegmentedSpans(fullText, sStart, sEnd, sessionEvs) {
    if (sessionEvs.length === 0) {
      return escapeHtml(fullText.slice(sStart, sEnd));
    }

    const pointSet = new Set([sStart, sEnd]);
    for (const ev of sessionEvs) {
      pointSet.add(Math.max(sStart, ev.start));
      pointSet.add(Math.min(sEnd, ev.start + ev.length));
    }
    const points = Array.from(pointSet).sort((a, b) => a - b);

    let out = '';
    for (let i = 0; i < points.length - 1; i++) {
      const segStart = points[i];
      const segEnd = points[i + 1];
      if (segEnd <= segStart) continue;

      const sliceText = fullText.slice(segStart, segEnd);
      const covering = sessionEvs.filter((ev) => ev.start <= segStart && ev.start + ev.length >= segEnd);

      if (covering.length === 0) {
        out += escapeHtml(sliceText);
        continue;
      }

      const isDirect = covering.some((e) => e.evidenceRole === 'DirectExecution' || e.evidenceRole === 'DirectAttribute');
      const cls = isDirect ? 'ev-mark ev-mark-direct' : 'ev-mark ev-mark-context';
      const factIds = Array.from(new Set(covering.map((e) => e.factId))).join(',');
      const evIds = covering.map((e) => e.evidenceId).join(',');
      const tooltip = covering.map((e) =>
        `${e.factId} · ${e.field} (${e.verificationStatus}) [${e.start}, ${e.start + e.length})`
      ).join('\n');

      out += `<span class="${cls}" data-fact-ids="${escapeHtml(factIds)}" data-ev-ids="${escapeHtml(evIds)}" title="${escapeHtml(tooltip)}">${escapeHtml(sliceText)}</span>`;
    }
    return out;
  }

  function renderSessionFactCards(run) {
    const ext = run.extraction;
    const matchByFact = new Map((run.matchResults || []).map((m) => [m.factId, m]));
    const evsByFact = new Map();
    for (const ev of (ext.evidences || [])) {
      if (!evsByFact.has(ev.factId)) evsByFact.set(ev.factId, []);
      evsByFact.get(ev.factId).push(ev);
    }

    $('cm3EmptyState').classList.add('hidden');
    const container = $('cm3SessionResults');
    container.classList.remove('hidden');

    const sessions = ext.sessions || [];
    const facts = ext.facts || [];

    if (facts.length === 0) {
      container.innerHTML = `<div class="cm3-empty-box"><h3>未抽取出手术/操作事实</h3><p>当前文本中未识别到可解析的手术事实，可切换模式或检查原文格式。</p></div>`;
      return;
    }

    const filter = state.activeFilter;
    const html = sessions.map((session) => {
      const sessionFacts = facts.filter((f) => f.sessionId === session.sessionId).filter((f) => {
        const m = matchByFact.get(f.factId);
        if (filter === 'independent') return isPerformedStatus(f.executionStatus) && f.independence !== 'ComponentStep' && f.independence !== 'AuxiliaryStep';
        if (filter === 'auxiliary') return isPerformedStatus(f.executionStatus) && (f.independence === 'ComponentStep' || f.independence === 'AuxiliaryStep');
        if (filter === 'non-performed') return !isPerformedStatus(f.executionStatus);
        if (filter === 'review') {
          return (f.reviewFlags && f.reviewFlags.length > 0) ||
            (m && (m.status === 'MultiCandidate' || m.status === 'PartialMatch' || m.status === 'ReviewRequired' || m.status === 'SearchIncomplete' || !m.searchCompleted));
        }
        return true;
      });

      const factCardsHtml = sessionFacts.length > 0
        ? sessionFacts.map((fact) => renderSingleFactCard(fact, evsByFact.get(fact.factId) || [], matchByFact.get(fact.factId))).join('')
        : `<div class="muted" style="padding:8px 4px;">当前筛选条件下，该场次无匹配事实。</div>`;

      return `
        <div class="session-group">
          <div class="session-group-header">
            <div class="session-title">场次 ${session.sessionIndex || 1} · ${escapeHtml(session.sessionId)} ${session.sessionDateTime ? `(${escapeHtml(session.sessionDateTime)})` : ''}</div>
            <div class="mono muted">原文范围 [${session.start}, ${session.start + session.length}) · 共 ${sessionFacts.length} 条事实</div>
          </div>
          <div class="session-facts-wrap">${factCardsHtml}</div>
        </div>`;
    }).join('');

    container.innerHTML = html;
  }

  function renderSingleFactCard(fact, evidences, match) {
    const execInfo = EXECUTION_STATUS_MAP[fact.executionStatus] || { label: fact.executionStatus, cls: 'badge-muted' };
    const indInfo = INDEPENDENCE_MAP[fact.independence] || { label: fact.independence, cls: 'badge-muted' };
    const matchInfo = match ? (MATCH_STATUS_MAP[match.status] || { label: match.status, cls: 'badge-muted' }) : { label: '无推理结果', cls: 'badge-muted' };

    const headline = buildFactHeadline(fact);
    const attrs = [
      { k: '核心动作 (Action)', v: formatTermValue(fact.action) },
      { k: '靶对象 (Target)', v: formatTermValue(fact.target) },
      { k: '解剖部位', v: joinNonEmpty([fact.anatomicalSite, fact.subsite], ' / ') },
      { k: '解剖层次', v: fact.anatomicalLayer || '-' },
      { k: '解剖侧别', v: LATERALITY_MAP[fact.laterality] || fact.laterality || '-' },
      { k: '手术入路', v: fact.approach || '-' },
      { k: '切除/操作范围', v: fact.extent || '-' },
      { k: '器械/材料', v: (fact.deviceOrMaterial && fact.deviceOrMaterial.length) ? fact.deviceOrMaterial.join('、') : '-' },
      { k: '时间归属', v: TEMPORAL_MAP[fact.temporalScope] || fact.temporalScope || '-' },
      { k: '抽取置信度', v: formatPercent(fact.extractionConfidence) }
    ];

    const attrsHtml = attrs.map((a) => `
      <div class="attr-item">
        <span class="attr-k">${escapeHtml(a.k)}</span>
        <span class="attr-v">${escapeHtml(a.v)}</span>
      </div>`).join('');

    const relationsHtml = (fact.relations && fact.relations.length > 0)
      ? `<div class="mt-8" style="font-size:12px;"><strong>事实关系：</strong>${fact.relations.map((r) =>
          `<span class="badge badge-purple">${escapeHtml(r.relationType)} → ${escapeHtml(r.toFactId)}</span>`
        ).join(' ')}</div>`
      : '';

    const reviewFlagsHtml = (fact.reviewFlags && fact.reviewFlags.length > 0)
      ? `<div class="mt-8" style="font-size:12px;"><strong>抽取复核提示：</strong>${fact.reviewFlags.map((fl) =>
          `<span class="badge badge-warn">${escapeHtml(fl)}</span>`
        ).join(' ')}</div>`
      : '';

    const evChipsHtml = evidences.length > 0
      ? `<div class="ev-chip-list">${evidences.map((ev) => {
          const stCls = ev.verificationStatus === 'Verified' ? 'verified'
            : ev.verificationStatus === 'SpanAmbiguous' ? 'ambiguous' : 'rejected';
          const spanText = ev.start != null && ev.length != null ? `[${ev.start},${ev.start + ev.length})` : '未定位';
          return `<button type="button" class="ev-chip ${stCls}" data-focus-fact="${escapeHtml(fact.factId)}" data-focus-ev="${escapeHtml(ev.evidenceId)}" title="点击在左侧高亮原文：${escapeHtml(ev.quote)}">
            <span class="mono muted">${escapeHtml(ev.field)}</span>
            <span class="ev-quote-text">“${escapeHtml(ev.quote)}”</span>
            <span class="mono muted">${escapeHtml(spanText)}</span>
          </button>`;
        }).join('')}</div>`
      : `<div class="muted mt-8" style="font-size:12px;">该事实未绑定原文证据跨度。</div>`;

    const matchHtml = match ? renderMatchEngineSection(match) : '<div class="muted">未执行索引推理</div>';

    return `
      <article class="fact-card" data-fact-card="${escapeHtml(fact.factId)}">
        <div class="fact-card-head" data-focus-fact="${escapeHtml(fact.factId)}" title="点击在左侧高亮该事实的全部原文证据">
          <div class="fact-headline">
            <span class="fact-id-tag">${escapeHtml(fact.factId)}</span>
            <span class="fact-title-text">${escapeHtml(headline)}</span>
          </div>
          <div class="fact-badges">
            <span class="badge ${execInfo.cls}">${escapeHtml(execInfo.label)}</span>
            <span class="badge ${indInfo.cls}">${escapeHtml(indInfo.label)}</span>
            <span class="badge ${matchInfo.cls}">${escapeHtml(matchInfo.label)}</span>
          </div>
        </div>
        <div class="fact-card-body">
          <div class="engine-section engine-section-e1">
            <div class="engine-sec-title">
              <span>引擎一 · 独立手术事实与原文证据（零编码污染）</span>
              <span class="mono muted">点击下方证据徽章定位原文</span>
            </div>
            <div class="fact-attr-grid">${attrsHtml}</div>
            ${relationsHtml}
            ${reviewFlagsHtml}
            ${evChipsHtml}
          </div>

          <div class="engine-section engine-section-e2">
            <div class="engine-sec-title">
              <span>引擎二 · CM3 索引树与转引图确定性推理</span>
              <span class="mono muted">置信度 ${formatPercent(match?.indexMatchConfidence)}</span>
            </div>
            ${matchHtml}
          </div>
        </div>
      </article>`;
  }

  function renderMatchEngineSection(match) {
    const parts = [];

    // 候选编码列表
    if (match.candidates && match.candidates.length > 0) {
      parts.push(`<div class="cm3-candidate-list">${match.candidates.map((c) => renderCandidateBox(c)).join('')}</div>`);
    } else if (match.status === 'OmittedByIndexRule') {
      parts.push(`<div class="partial-path-box">命中 CM3 索引 <strong>省略编码（Omit code）</strong> 例外规则：按索引指引不单独编码。</div>`);
    } else if (!match.partialPaths || match.partialPaths.length === 0) {
      parts.push(`<div class="muted" style="font-size:13px;">未找到可落码的 CM3 候选路径。</div>`);
    }

    // 部分匹配路径
    if (match.partialPaths && match.partialPaths.length > 0) {
      const ppHtml = match.partialPaths.slice(0, 5).map((p) => {
        const pathText = (p.fullIndexPath || []).join(' → ');
        const missing = (p.missingConditions && p.missingConditions.length > 0)
          ? `缺失条件：${p.missingConditions.join('；')}`
          : '到达中间节点未达终点码';
        return `<div class="partial-path-box">
          <div><strong>部分匹配路径：</strong>${escapeHtml(pathText)}</div>
          <div class="muted mt-8">${escapeHtml(missing)}</div>
        </div>`;
      }).join('');
      parts.push(ppHtml);
    }

    // 未解析转引
    if (match.unresolvedReferrals && match.unresolvedReferrals.length > 0) {
      parts.push(`<div class="referral-box"><strong>未解析/歧义转引 (${match.unresolvedReferrals.length})：</strong>${
        match.unresolvedReferrals.map((r) => `${escapeHtml(r.directiveType)} “${escapeHtml(r.rawDirectiveText)}” (${escapeHtml(r.parseStatus)})`).join('；')
      }</div>`);
    }

    // 复核原因
    if (match.reviewReasons && match.reviewReasons.length > 0) {
      parts.push(`<div class="mt-8" style="display:flex;flex-wrap:wrap;gap:6px;">${
        match.reviewReasons.map((r) => `<span class="badge badge-warn">${escapeHtml(r)}</span>`).join('')
      }</div>`);
    }

    // AI 临床差异解读
    if (match.candidateDifferenceExplanation) {
      parts.push(`<div class="ai-explain-box"><strong>AI 候选临床差异解读（仅供参考，不改变定级）：</strong>\n${escapeHtml(match.candidateDifferenceExplanation)}</div>`);
    }

    // 推理元数据
    const completeLabel = match.searchCompleted
      ? 'SearchCompleted=true'
      : `SearchCompleted=false (${match.searchIncompleteReason || '触顶'})`;
    parts.push(`<div class="match-meta-row">
      <span>访问节点：${match.visitedNodeCount}</span>
      <span>展开分支：${match.expandedBranchCount}</span>
      <span>最大转引深度：${match.maxReferralDepthReached}</span>
      <span>${escapeHtml(completeLabel)}</span>
    </div>`);

    return parts.join('');
  }

  function renderCandidateBox(cand) {
    const codeCls = cand.codeApproved ? 'cm3-code-pill' : 'cm3-code-pill unapproved';
    const approvedBadge = cand.codeApproved
      ? `<span class="badge badge-ok">${escapeHtml(cand.codeExpressionType)} · 已核准</span>`
      : `<span class="badge badge-warn">${escapeHtml(cand.codeExpressionType)} · 待核准</span>`;

    const sourcesHtml = (cand.matchSources || []).map((s) =>
      `<span class="badge badge-info">${escapeHtml(SOURCE_KIND_MAP[s] || s)}</span>`
    ).join('');

    // 主路径面包屑（每个节点可点击查索引树详情）
    const nodeIds = cand.sourceNodeIds || [];
    const segs = cand.fullIndexPath || [];
    const breadcrumbsHtml = segs.map((seg, i) => {
      const nid = nodeIds[i];
      const arrow = i > 0 ? `<span class="path-arrow">→</span>` : '';
      if (nid !== undefined && nid !== null) {
        return `${arrow}<button type="button" class="path-node-btn" data-node-id="${nid}" title="点击查看 CM3 索引树节点 #${nid}">${escapeHtml(seg)} <span class="mono muted">#${nid}</span></button>`;
      }
      return `${arrow}<span class="path-node-btn">${escapeHtml(seg)}</span>`;
    }).join('');

    // 支持路径明细折叠区
    const paths = cand.paths || [];
    const detailHtml = paths.length > 0 ? `
      <details class="path-details">
        <summary>展开检索路径与转引边详情（共 ${paths.length} 条支持路径）</summary>
        ${paths.map((p, idx) => renderPathEvidenceDetail(p, idx)).join('')}
      </details>` : '';

    const reviewHtml = (cand.reviewReasons && cand.reviewReasons.length > 0)
      ? `<div class="mt-8">${cand.reviewReasons.map((r) => `<span class="badge badge-warn">${escapeHtml(r)}</span>`).join(' ')}</div>`
      : '';

    const codeAlsoHtml = (cand.codeAlsoNotes && cand.codeAlsoNotes.length > 0)
      ? `<div class="referral-box"><strong>另编码提示 (Code Also)：</strong>${escapeHtml(cand.codeAlsoNotes.join('；'))}</div>`
      : '';

    return `
      <div class="cm3-cand-box">
        <div class="cm3-cand-head">
          <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">
            <span class="${codeCls}">${escapeHtml(cand.codeExpression)}</span>
            ${approvedBadge}
            ${sourcesHtml}
          </div>
          <span class="mono muted">置信度 ${formatPercent(cand.indexMatchConfidence)}</span>
        </div>
        <div class="path-breadcrumbs">${breadcrumbsHtml}</div>
        ${codeAlsoHtml}
        ${reviewHtml}
        ${detailHtml}
      </div>`;
  }

  function renderPathEvidenceDetail(path, idx) {
    const steps = path.steps || [];
    const rows = steps.map((s) => `
      <tr>
        <td><button type="button" class="path-node-btn" data-node-id="${s.nodeId}">#${s.nodeId}</button></td>
        <td class="mono">${s.excelRow}</td>
        <td>${escapeHtml(s.pathSegment)}</td>
        <td>${escapeHtml(SOURCE_KIND_MAP[s.sourceKind] || s.sourceKind)}</td>
        <td class="mono">${escapeHtml((s.supportingEvidenceIds || []).join(', ') || '-')}</td>
      </tr>`).join('');

    const refs = (path.referralEdges && path.referralEdges.length > 0)
      ? `<div class="referral-box"><strong>经过转引边：</strong>${path.referralEdges.map((r) =>
          `<span class="mono">#${r.fromNodeId}</span> --[${escapeHtml(r.directiveType)}: ${escapeHtml(r.rawDirectiveText)}]--> ${r.targetNodeId ? `<button type="button" class="path-node-btn" data-node-id="${r.targetNodeId}">#${r.targetNodeId}</button>` : escapeHtml(r.parseStatus)}`
        ).join(' ｜ ')}</div>`
      : '';

    return `
      <div class="mt-8">
        <div class="muted" style="font-size:11px;">支持路径 #${idx + 1} · 得分 ${typeof path.pathScore === 'number' ? path.pathScore.toFixed(2) : '-'}</div>
        <table class="step-table">
          <thead><tr><th>NodeId</th><th>Excel行</th><th>路径节点</th><th>证据来源</th><th>支撑证据ID</th></tr></thead>
          <tbody>${rows}</tbody>
        </table>
        ${refs}
      </div>`;
  }

  function renderReviewSection(run) {
    const facts = run.extraction.facts || [];
    const matchByFact = new Map((run.matchResults || []).map((m) => [m.factId, m]));
    const sec = $('cm3ReviewSection');
    const rowsEl = $('cm3ReviewRows');

    if (facts.length === 0) {
      sec.classList.add('hidden');
      return;
    }

    sec.classList.remove('hidden');
    rowsEl.innerHTML = facts.map((fact) => {
      const m = matchByFact.get(fact.factId);
      const defaultCode = (m && m.candidates && m.candidates.length === 1 && isPerformedStatus(fact.executionStatus))
        ? m.candidates[0].codeExpression
        : '';
      const candHint = (m && m.candidates && m.candidates.length > 0)
        ? m.candidates.map((c) => c.codeExpression).join(', ')
        : '无候选';
      return `
        <div class="review-row-item" data-review-fact="${escapeHtml(fact.factId)}">
          <strong class="mono">${escapeHtml(fact.factId)}</strong>
          <div><strong>${escapeHtml(buildFactHeadline(fact))}</strong> <span class="muted">(${escapeHtml(fact.executionStatus)} · 候选: ${escapeHtml(candHint)})</span></div>
          <input type="text" class="rev-code-input mono" value="${escapeHtml(defaultCode)}" placeholder="人工确认CM3码(逗号分隔)" />
          <select class="rev-verdict-select">
            <option value="Correct">解析与推理正确</option>
            <option value="FactExtractionError">事实抽取有误</option>
            <option value="IndexMatchingError">索引推理有误</option>
            <option value="NeedAliasOrRule">需补词证别名/规则</option>
            <option value="NotCodeable">非应编码项（不编码）</option>
          </select>
          <input type="text" class="rev-note-input" placeholder="核对备注（可选）" />
        </div>`;
    }).join('');
  }

  function exportReviewJson() {
    if (!state.lastResponse) return;
    const run = state.lastResponse.result;
    const rows = Array.from(document.querySelectorAll('#cm3ReviewRows .review-row-item'));
    const reviewer = $('cm3ReviewerInput').value.trim() || 'ClinicalReviewer';

    const operations = rows.map((row) => {
      const factId = row.dataset.reviewFact;
      const fact = run.extraction.facts.find((f) => f.factId === factId);
      const ev = run.extraction.evidences.find((e) => e.factId === factId && e.start != null && e.length != null);
      const codesRaw = row.querySelector('.rev-code-input').value.trim();
      const codes = codesRaw ? codesRaw.split(/[,，\s]+/).filter(Boolean) : [];
      const verdict = row.querySelector('.rev-verdict-select').value;
      const note = row.querySelector('.rev-note-input').value.trim();
      return {
        factId,
        sessionId: fact?.sessionId || null,
        executionStatus: fact?.executionStatus || null,
        start: ev?.start ?? null,
        length: ev?.length ?? null,
        expectedCodes: codes,
        reviewVerdict: verdict,
        note: note || null
      };
    });

    // 脱敏导出：不导出完整患者病历原文，仅导出匿名记录编号、坐标与编码核对结果
    const exportObj = {
      schemaVersion: 'cm3-manual-review-export-v1',
      exportedAtUtc: new Date().toISOString(),
      reviewer,
      recordId: run.recordId || $('recordIdInput').value.trim() || 'ANONYMOUS-01',
      knowledgeVersionId: run.knowledgeVersionId,
      knowledgeSha256: run.knowledgeSha256,
      aiRequested: state.lastResponse.requestedAiAssist,
      aiDegraded: run.aiDegraded,
      operations
    };

    const blob = new Blob([JSON.stringify(exportObj, null, 2)], { type: 'application/json;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `cm3-review-${exportObj.recordId.replace(/[^a-zA-Z0-9_-]/g, '_')}.json`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
    $('exportFeedback').textContent = `已导出脱敏核对文件：${a.download}`;
  }

  function focusFactOrEvidence(factId, evidenceId) {
    state.focusedFactId = factId;
    state.focusedEvidenceId = evidenceId || null;

    if (!$('tabHighlightSource').disabled) {
      switchSourceTab('highlight');
    }

    // 清除旧聚焦
    document.querySelectorAll('.ev-mark.ev-focused').forEach((el) => el.classList.remove('ev-focused'));
    document.querySelectorAll('.fact-card.fact-focused').forEach((el) => el.classList.remove('fact-focused'));

    if (!factId) {
      $('btnClearFocus').classList.add('hidden');
      return;
    }

    $('btnClearFocus').classList.remove('hidden');

    const card = document.querySelector(`.fact-card[data-fact-card="${CSS.escape(factId)}"]`);
    if (card) card.classList.add('fact-focused');

    const marks = Array.from(document.querySelectorAll('#highlightedRecordView .ev-mark'));
    let firstHit = null;
    for (const mark of marks) {
      const fIds = (mark.dataset.factIds || '').split(',');
      const eIds = (mark.dataset.evIds || '').split(',');
      const matched = evidenceId ? eIds.includes(evidenceId) : fIds.includes(factId);
      if (matched) {
        mark.classList.add('ev-focused');
        if (!firstHit) firstHit = mark;
      }
    }
    if (firstHit) {
      firstHit.scrollIntoView({ behavior: 'smooth', block: 'center' });
    }
  }

  async function openNodeDetailModal(nodeId) {
    const modal = $('cm3NodeModal');
    const body = $('cm3NodeModalBody');
    $('cm3NodeModalTitle').textContent = `CM3 索引节点 #${nodeId}`;
    $('cm3NodeModalSub').textContent = '加载中...';
    body.innerHTML = '正在读取 CM3 内存索引快照...';
    modal.classList.remove('hidden');

    try {
      const resp = await fetch(`/api/v1/cm3/index/nodes/${encodeURIComponent(nodeId)}`);
      if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
      const d = await resp.json();

      $('cm3NodeModalTitle').textContent = `${d.pathSegment || d.indexName} (#${d.nodeId})`;
      $('cm3NodeModalSub').textContent = `Excel 第 ${d.excelRow} 行 · Level ${d.level} · ParentId=${d.parentId} · 编码: ${d.codeText || '无'}`;

      const ancestorsHtml = (d.ancestors || []).map((a, i) =>
        `${i > 0 ? '<span class="path-arrow">→</span>' : ''}<button type="button" class="path-node-btn" data-node-id="${a.nodeId}">${escapeHtml(a.pathSegment)} <span class="mono muted">#${a.nodeId}</span></button>`
      ).join('');

      const directivesHtml = (d.directives && d.directives.length > 0)
        ? d.directives.map((dir) => `<div><span class="badge badge-info">${escapeHtml(dir.type)}</span> <span class="muted">(${escapeHtml(dir.column)})</span> ${escapeHtml(dir.rawText)}</div>`).join('')
        : '<span class="muted">无索引指引</span>';

      const childrenHtml = (d.children && d.children.length > 0)
        ? `<div class="search-results">${d.children.map((ch) => `
            <div class="search-result-item" data-node-id="${ch.nodeId}" style="cursor:pointer;">
              <div><strong>${escapeHtml(ch.pathSegment)}</strong> <span class="mono muted">#${ch.nodeId} · 行 ${ch.excelRow}</span></div>
              <div class="mono">${escapeHtml(ch.codeText || '无编码')} ${ch.directiveCount > 0 ? `· ${ch.directiveCount} 条指引` : ''}</div>
            </div>`).join('')}</div>`
        : '<span class="muted">无子节点（叶子节点）</span>';

      body.innerHTML = `
        <div class="subblock">
          <div class="subblock-title">祖先路径</div>
          <div class="path-breadcrumbs">${ancestorsHtml || '<span class="muted">根节点</span>'}</div>
        </div>
        <div class="subblock mt-12">
          <div class="subblock-title">节点核心信息</div>
          <div class="fact-attr-grid">
            <div class="attr-item"><span class="attr-k">原始中文</span><span class="attr-v">${escapeHtml(d.rawChinese || '-')}</span></div>
            <div class="attr-item"><span class="attr-k">原始英文</span><span class="attr-v">${escapeHtml(d.rawEnglish || '-')}</span></div>
            <div class="attr-item"><span class="attr-k">编码列原文</span><span class="attr-v mono">${escapeHtml(d.codeText || '-')}</span></div>
            <div class="attr-item"><span class="attr-k">码形与核准</span><span class="attr-v">${escapeHtml(d.codeExpressionType)} · ${d.codeApproved ? '已核准' : '未核准'}</span></div>
            <div class="attr-item"><span class="attr-k">主导词状态</span><span class="attr-v">${escapeHtml(d.leadTermStatus || '-')}</span></div>
            <div class="attr-item"><span class="attr-k">质检标记</span><span class="attr-v">${escapeHtml((d.qualityFlags || []).join(', ') || '无')}</span></div>
          </div>
        </div>
        <div class="subblock mt-12">
          <div class="subblock-title">原始索引指引 (${(d.directives || []).length})</div>
          <div style="display:flex;flex-direction:column;gap:6px;">${directivesHtml}</div>
        </div>
        <div class="subblock mt-12">
          <div class="subblock-title">直接子节点 (${(d.children || []).length})</div>
          ${childrenHtml}
        </div>`;
    } catch (err) {
      body.innerHTML = `<div class="alert alert-err">加载节点失败：${escapeHtml(err.message)}</div>`;
    }
  }

  async function runIndexSearch(e) {
    e.preventDefault();
    const q = $('cm3IndexSearchInput').value.trim();
    const resEl = $('cm3IndexSearchResults');
    if (!q) {
      resEl.innerHTML = '<div class="muted">请输入关键词或 CM3 编码。</div>';
      return;
    }
    resEl.innerHTML = '<div class="muted">检索中...</div>';
    try {
      const resp = await fetch(`/api/v1/cm3/index/search?q=${encodeURIComponent(q)}&limit=40`);
      if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
      const items = await resp.json();
      if (!items.length) {
        resEl.innerHTML = '<div class="muted">未检索到匹配的 CM3 索引节点。</div>';
        return;
      }
      resEl.innerHTML = items.map((it) => `
        <div class="search-result-item" data-node-id="${it.nodeId}" style="cursor:pointer;">
          <div>
            <strong>${escapeHtml(it.pathSegment)}</strong>
            <span class="mono muted">#${it.nodeId} · 行 ${it.excelRow} · L${it.level}</span>
            <div class="muted" style="font-size:12px;">${escapeHtml(it.originalPath)}</div>
          </div>
          <div style="text-align:right;">
            <span class="badge ${it.codeApproved ? 'badge-ok' : 'badge-muted'} mono">${escapeHtml(it.codeText || '无码')}</span>
            ${it.directiveCount > 0 ? `<div class="muted" style="font-size:11px;">${it.directiveCount} 条指引</div>` : ''}
          </div>
        </div>`).join('');
    } catch (err) {
      resEl.innerHTML = `<div class="alert alert-err">检索失败：${escapeHtml(err.message)}</div>`;
    }
  }

  function buildFactHeadline(fact) {
    if (fact.sourceTitleText) return fact.sourceTitleText;
    const pieces = [];
    if (fact.approach) pieces.push(fact.approach);
    if (fact.laterality && fact.laterality !== 'Unspecified' && fact.laterality !== 'NotApplicable') {
      pieces.push(LATERALITY_MAP[fact.laterality] || fact.laterality);
    }
    if (fact.target?.raw) pieces.push(fact.target.raw);
    else if (fact.anatomicalSite) pieces.push(fact.anatomicalSite);
    if (fact.extent) pieces.push(fact.extent);
    if (fact.action?.raw) pieces.push(fact.action.raw);
    return pieces.join('') || fact.factId;
  }

  function formatTermValue(tv) {
    if (!tv) return '-';
    if (tv.normalized && tv.normalized !== tv.raw) return `${tv.raw}（规范：${tv.normalized}）`;
    return tv.raw || '-';
  }

  function joinNonEmpty(arr, sep) {
    const valid = arr.filter((x) => x && String(x).trim());
    return valid.length ? valid.join(sep) : '-';
  }

  function bindEvents() {
    $('btnModeAi').addEventListener('click', () => setMode(true));
    $('btnModeDet').addEventListener('click', () => setMode(false));

    $('recordTextInput').addEventListener('input', updateCharCount);
    $('btnRunCm3').addEventListener('click', runCm3Stream);
    $('btnCancelCm3').addEventListener('click', () => state.abortController?.abort());

    $('tabEditSource').addEventListener('click', () => switchSourceTab('edit'));
    $('tabHighlightSource').addEventListener('click', () => switchSourceTab('highlight'));
    $('btnClearFocus').addEventListener('click', () => focusFactOrEvidence(null, null));

    $('btnCopySource').addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText($('recordTextInput').value);
      } catch { /* ignore */ }
    });
    $('btnClearSource').addEventListener('click', () => {
      $('recordTextInput').value = '';
      updateCharCount();
    });

    // 事实筛选
    $('factFilterBar').addEventListener('click', (e) => {
      const btn = e.target.closest('[data-filter]');
      if (!btn) return;
      state.activeFilter = btn.dataset.filter;
      document.querySelectorAll('#factFilterBar .filter-btn').forEach((b) => b.classList.toggle('active', b === btn));
      if (state.lastResponse) renderSessionFactCards(state.lastResponse.result);
    });

    // 右侧点击事实/证据/索引节点委托
    $('cm3SessionResults').addEventListener('click', (e) => {
      const nodeBtn = e.target.closest('[data-node-id]');
      if (nodeBtn) {
        e.stopPropagation();
        openNodeDetailModal(Number(nodeBtn.dataset.nodeId));
        return;
      }
      const evChip = e.target.closest('[data-focus-ev]');
      if (evChip) {
        e.stopPropagation();
        focusFactOrEvidence(evChip.dataset.focusFact, evChip.dataset.focusEv);
        return;
      }
      const head = e.target.closest('[data-focus-fact]');
      if (head) {
        focusFactOrEvidence(head.dataset.focusFact, null);
      }
    });

    // 左侧点击高亮原文联动聚焦右侧事实卡片
    $('highlightedRecordView').addEventListener('click', (e) => {
      const mark = e.target.closest('.ev-mark');
      if (!mark) return;
      const firstFactId = (mark.dataset.factIds || '').split(',')[0];
      if (!firstFactId) return;
      focusFactOrEvidence(firstFactId, null);
      const card = document.querySelector(`.fact-card[data-fact-card="${CSS.escape(firstFactId)}"]`);
      if (card) card.scrollIntoView({ behavior: 'smooth', block: 'center' });
    });

    // 弹窗内部节点钻取
    document.body.addEventListener('click', (e) => {
      const closeTarget = e.target.closest('[data-close]');
      if (closeTarget) {
        $(closeTarget.dataset.close)?.classList.add('hidden');
        return;
      }
      const modalNode = e.target.closest('#cm3NodeModal [data-node-id], #cm3SearchModal [data-node-id]');
      if (modalNode) {
        $('cm3SearchModal').classList.add('hidden');
        openNodeDetailModal(Number(modalNode.dataset.nodeId));
      }
    });

    $('btnOpenCm3Search').addEventListener('click', () => {
      $('cm3SearchModal').classList.remove('hidden');
      $('cm3IndexSearchInput').focus();
    });
    $('cm3IndexSearchForm').addEventListener('submit', runIndexSearch);

    $('btnToggleCm3Json').addEventListener('click', () => {
      $('cm3JsonModal').classList.remove('hidden');
    });
    $('btnCopyCm3Json').addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText($('cm3RawJsonPre').textContent || '');
      } catch { /* ignore */ }
    });

    $('btnExportLabelJson').addEventListener('click', exportReviewJson);

    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape') {
        ['cm3NodeModal', 'cm3SearchModal', 'cm3JsonModal'].forEach((id) => $(id).classList.add('hidden'));
      }
    });
  }

  initPresets();
  bindEvents();
  loadStatus();
})();
