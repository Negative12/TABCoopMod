param(
    [string]$MetricsJsonPath = "",
    [string]$OutputHtmlPath = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$repoRoot = Resolve-TabRepoRoot
if ([string]::IsNullOrWhiteSpace($MetricsJsonPath)) {
    $MetricsJsonPath = Join-Path $repoRoot "reports\trial10_900_panorama_metrics.json"
}
if ([string]::IsNullOrWhiteSpace($OutputHtmlPath)) {
    $OutputHtmlPath = Join-Path $repoRoot "reports\trial10_900_panorama_report.html"
}

if (-not (Test-Path $MetricsJsonPath)) {
    throw "Trial-10 metrics JSON not found: $MetricsJsonPath"
}

$rawJson = (Get-Content -Path $MetricsJsonPath -Raw -Encoding UTF8).Trim()

$html = @'
<!DOCTYPE html>
<html lang="zh-CN">
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>《亿万僵尸》900% 酸蚀之地 · 10 种子多基地选址优化 &amp; 原版废墟配额全景试验页</title>
  <style>
    :root {
      --bg: #0b0d11;
      --panel: #141820;
      --panel-2: #1a202b;
      --border: #2c3647;
      --brass: #d4a656;
      --brass-bright: #f0c975;
      --brass-dim: rgba(212, 166, 86, 0.16);
      --text: #e8edf5;
      --muted: #93a1b8;
      --green: #4cd48c;
      --red: #f26b6b;
      --cyan: #59c8f0;
      --amber: #f2a94d;
      --purple: #b58cff;
      --p1: #1e90ff;
      --p2: #00ff7f;
      --p3: #ff9f43;
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      background: radial-gradient(circle at top center, #19202d 0%, var(--bg) 56%);
      color: var(--text);
      font-family: "Segoe UI", "Microsoft YaHei", "PingFang SC", sans-serif;
      line-height: 1.55;
    }
    .container { max-width: 1740px; margin: 0 auto; padding: 24px 22px 72px; }
    header.hero {
      background: linear-gradient(135deg, rgba(26,33,45,0.96), rgba(14,17,24,0.98));
      border: 1px solid rgba(212,166,86,0.4);
      border-radius: 14px;
      padding: 22px 28px;
      margin-bottom: 18px;
      box-shadow: 0 20px 46px rgba(0,0,0,0.48);
    }
    .hero-top {
      display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 10px;
    }
    .hero-tag {
      display: inline-block; padding: 3px 11px; border-radius: 999px; font-size: 12px; font-weight: 700;
      letter-spacing: 0.05em; color: var(--brass-bright); background: var(--brass-dim);
      border: 1px solid rgba(212,166,86,0.42);
    }
    .nav-links { display: flex; flex-wrap: wrap; gap: 8px; }
    .nav-link {
      color: var(--cyan); text-decoration: none; font-size: 12px; font-weight: 600;
      padding: 5px 11px; border-radius: 8px; border: 1px solid rgba(89,200,240,0.3);
      background: rgba(89,200,240,0.08);
    }
    .nav-link:hover { background: rgba(89,200,240,0.18); }
    h1 { margin: 0 0 8px; font-size: 25px; font-weight: 700; color: #fff; }
    .hero-sub { color: var(--muted); margin: 0 0 16px; max-width: 1280px; font-size: 13.5px; }
    .pillars {
      display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 10px; margin-bottom: 16px;
    }
    .pillar {
      background: rgba(11,13,17,0.65); border: 1px solid var(--border); border-radius: 10px;
      padding: 10px 13px; font-size: 12.5px; color: var(--muted);
    }
    .pillar strong { color: var(--brass-bright); display: block; margin-bottom: 2px; font-size: 13px; }
    .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(190px, 1fr)); gap: 10px; }
    .kpi {
      background: var(--panel-2); border: 1px solid var(--border); border-radius: 10px; padding: 11px 14px;
    }
    .kpi .label { font-size: 11.5px; color: var(--muted); }
    .kpi .value { font-size: 20px; font-weight: 700; color: var(--brass-bright); margin-top: 2px; }
    .kpi .value.ok { color: var(--green); }
    .kpi .value.warn { color: var(--amber); }
    .kpi .value.bad { color: var(--red); }
    .kpi .sub { font-size: 11px; color: var(--muted); margin-top: 2px; }

    .controls-bar {
      position: sticky; top: 8px; z-index: 30;
      display: flex; flex-direction: column; gap: 8px;
      padding: 11px 15px; margin-bottom: 16px;
      background: rgba(20, 24, 32, 0.95); border: 1px solid rgba(212,166,86,0.28);
      border-radius: 12px; backdrop-filter: blur(8px); box-shadow: 0 10px 26px rgba(0,0,0,0.42);
    }
    .ctrl-row { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; justify-content: space-between; }
    .tab-group { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; }
    .tab-btn {
      border: 1px solid var(--border); background: var(--panel-2); color: var(--text);
      padding: 4px 10px; border-radius: 7px; cursor: pointer; font-size: 12px; font-weight: 600; transition: 0.15s;
    }
    .tab-btn:hover { border-color: var(--brass); }
    .tab-btn.active { background: var(--brass); color: #111317; border-color: var(--brass-bright); }
    .tab-btn.toggle-on { background: rgba(76,212,140,0.14); border-color: rgba(76,212,140,0.5); color: var(--green); }
    .seed-flag {
      display: inline-block; margin-left: 4px; padding: 0 4px; border-radius: 4px; font-size: 10px;
      background: rgba(242,169,77,0.22); color: var(--amber);
    }
    .tab-btn.active .seed-flag { background: rgba(0,0,0,0.28); color: #fff; }

    .legend { display: flex; flex-wrap: wrap; gap: 14px; font-size: 12px; color: var(--muted); margin-bottom: 14px; padding: 0 4px; }
    .legend span { display: inline-flex; align-items: center; gap: 6px; }
    .dot { width: 10px; height: 10px; border-radius: 50%; display: inline-block; }

    .scenario-card {
      background: var(--panel); border: 1px solid var(--border); border-radius: 14px;
      padding: 18px 20px; margin-bottom: 24px; box-shadow: 0 12px 30px rgba(0,0,0,0.34);
    }
    .sc-head {
      display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 12px;
    }
    .sc-title { font-size: 18px; font-weight: 700; margin: 0; color: #fff; }
    .sc-meta { font-size: 12.5px; color: var(--muted); margin-top: 2px; }

    .pano-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(310px, 1fr));
      gap: 12px;
      margin-bottom: 14px;
    }

    .pano-box {
      background: #0d1016; border: 1px solid var(--border); border-radius: 11px; overflow: hidden;
      display: flex; flex-direction: column;
    }
    .pano-box.highlight-doom { border-color: rgba(242,169,77,0.65); box-shadow: 0 0 18px rgba(242,169,77,0.12); }
    .pano-bar {
      display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 5px;
      padding: 7px 10px; background: var(--panel-2); border-bottom: 1px solid var(--border); font-size: 12px;
    }
    .pills-row { display: flex; gap: 5px; align-items: center; flex-wrap: wrap; }
    .pill {
      display: inline-block; padding: 2px 7px; border-radius: 6px; font-size: 11px; font-weight: 700;
    }
    .pill-1p { background: rgba(147,161,184,0.18); color: #dce3ee; border: 1px solid rgba(147,161,184,0.4); }
    .pill-2p { background: rgba(89,200,240,0.16); color: var(--cyan); border: 1px solid rgba(89,200,240,0.4); }
    .pill-3p { background: rgba(212,166,86,0.2); color: var(--brass-bright); border: 1px solid rgba(212,166,86,0.45); }
    .pill-sep { background: rgba(76,212,140,0.14); color: var(--green); border: 1px solid rgba(76,212,140,0.4); }
    .pill-cls { background: rgba(181,140,255,0.16); color: var(--purple); border: 1px solid rgba(181,140,255,0.45); }
    .pill-doom { background: rgba(242,169,77,0.22); color: var(--amber); border: 1px solid rgba(242,169,77,0.55); }

    .pano-img-wrap {
      position: relative; aspect-ratio: 1 / 1; background: #07090d; overflow: hidden; cursor: zoom-in;
    }
    .pano-img-wrap img { width: 100%; height: 100%; object-fit: cover; display: block; transition: transform 0.22s ease; }
    .pano-img-wrap:hover img { transform: scale(1.015); }

    .cc-overlay { position: absolute; inset: 0; pointer-events: none; transition: opacity 0.2s; }
    .cc-overlay.hidden { opacity: 0; }
    .cc-overlay svg.overlay-lines { position: absolute; inset: 0; width: 100%; height: 100%; }

    .cc-pin { position: absolute; transform: translate(-50%, -50%); }
    .cc-pin .core {
      width: 12px; height: 12px; border-radius: 50%; border: 2px solid #fff;
      box-shadow: 0 0 10px rgba(0,0,0,0.95);
    }
    .cc-pin .lbl {
      position: absolute; left: 9px; top: -10px; white-space: nowrap;
      font-size: 10.5px; font-weight: 700; padding: 1px 5px; border-radius: 4px;
      background: rgba(10,12,17,0.88); color: #fff; border: 1px solid rgba(255,255,255,0.28);
    }

    .zoom-hint {
      position: absolute; right: 8px; bottom: 8px; padding: 2px 7px; border-radius: 5px;
      background: rgba(0,0,0,0.74); border: 1px solid rgba(255,255,255,0.18);
      font-size: 10.5px; color: #ddd; pointer-events: none;
    }

    .pano-foot {
      padding: 7px 10px 8px; font-size: 11.5px; color: var(--muted);
      display: flex; flex-wrap: wrap; gap: 8px; justify-content: space-between;
      border-top: 1px solid rgba(44,54,71,0.55); background: #11151d;
    }
    .pano-foot strong { color: var(--text); }

    table.metrics { width: 100%; border-collapse: collapse; font-size: 12px; overflow-x: auto; display: block; }
    table.metrics th, table.metrics td {
      padding: 6px 9px; border-bottom: 1px solid var(--border); text-align: left; white-space: nowrap;
    }
    table.metrics th { color: var(--brass-bright); font-weight: 600; background: #181d27; font-size: 11px; }
    table.metrics tr:hover td { background: rgba(255,255,255,0.025); }
    .badge {
      display: inline-block; padding: 1px 6px; border-radius: 5px; font-size: 10.5px; font-weight: 700; margin-left: 4px;
    }
    .b-ok { background: rgba(76,212,140,0.16); color: var(--green); }
    .b-warn { background: rgba(242,169,77,0.18); color: var(--amber); }
    .b-info { background: rgba(89,200,240,0.16); color: var(--cyan); }
    .b-bad { background: rgba(242,107,107,0.18); color: var(--red); }

    /* Interactive Zoomable Lightbox */
    .lightbox {
      display: none; position: fixed; inset: 0; z-index: 100; background: rgba(4, 6, 9, 0.95);
      flex-direction: column; align-items: center; justify-content: center; padding: 16px;
    }
    .lightbox.open { display: flex; }
    .lb-toolbar {
      display: flex; flex-wrap: wrap; gap: 8px; align-items: center; justify-content: center;
      margin-bottom: 10px; z-index: 5;
    }
    .lb-btn {
      border: 1px solid var(--border); background: var(--panel-2); color: var(--text);
      padding: 5px 11px; border-radius: 7px; cursor: pointer; font-size: 12px; font-weight: 600;
    }
    .lb-btn:hover { border-color: var(--brass-bright); }
    .lb-btn.active { background: var(--brass); color: #111; border-color: var(--brass-bright); }
    .lb-stage {
      position: relative; width: min(82vh, 88vw); height: min(82vh, 88vw);
      border-radius: 10px; overflow: hidden; border: 1px solid rgba(212,166,86,0.55);
      background: #05070a; cursor: grab; user-select: none;
    }
    .lb-stage.dragging { cursor: grabbing; }
    .lb-canvas {
      position: absolute; inset: 0; width: 100%; height: 100%;
      transform-origin: 0 0; will-change: transform;
    }
    .lb-canvas img { width: 100%; height: 100%; object-fit: contain; display: block; pointer-events: none; }
    .lb-caption { text-align: center; margin-top: 8px; color: var(--brass-bright); font-size: 13px; }
  </style>
</head>
<body>
<div class="container">
  <header class="hero">
    <div class="hero-top">
      <span class="hero-tag">VO 900% · 10-SEED MULTI-BASE SITE SELECTION &amp; DOOM QUOTA TRIAL</span>
      <div class="nav-links">
        <a class="nav-link" href="multifaction_m4_panorama_report.html">↩ 查看 6 生态 M4 基线报告</a>
      </div>
    </div>
    <h1>《亿万僵尸》900% 酸蚀之地 · 10 张同种子跨人数/跨出生模式全景对比演示页</h1>
    <p class="hero-sub">
      针对「基地偶发嵌进大山模型」「多水体/碎地形荒岛求生」「保留原版窄口葫芦谷天谴图」以及「解除废墟 32 格死限回原版 ~19 格且控制分离模式发生率」四项改进，连续抽取 <strong>10 张酸蚀之地 900%（Pop 1.5× / Duration 0.8×）</strong> 地图，每张同种子实机渲染 <strong>1P 原版 / 2P 分离 / 2P 聚集 / 3P 分离 / 3P 聚集</strong> 共 50 张 2048×2048 全景图。点击任意全景图可滚轮放大或一键聚焦到 P1/P2/P3 指挥中心检查山体退距与周围地形。
    </p>

    <div class="pillars">
      <div class="pillar"><strong>1. 防嵌山退距缓冲（零改地形）</strong>选址严格保持基地 <code>[-6..+5]</code> 格零山体，彻底避开 <code>ZXMapDrawer</code> 偶网格扩张与 <code>2.5×</code> 巨峰贴图悬挑吞屋顶，废除盲拍山腹的裸 Fallback。</div>
      <div class="pillar"><strong>2. 防真荒岛 &amp; 保窄口天谴图</strong>强制接入全图最大连通陆地，采用两段漏斗（<code>R&le;14</code> 供电圈仅需 &ge;80 格保住狭小山谷，<code>&le;45</code> 步可达陆地 &ge;450 格筛除绝境孤岛）+ 24 向旋转寻优。</div>
      <div class="pillar"><strong>3. 不乱炸一夫当关后山</strong><code>PrepareBasePad</code> 绝不填水削山，仅疏通门口密林；<code>EnsureBaseCorridors</code> 放宽至 <code>5.5×</code> 绕行容忍，天然 U 型谷后山绝壁 100% 保留。</div>
      <div class="pillar"><strong>4. 废墟距离还原原版 + 配额门控</strong>绝对底线还原原版 <code>16 + 1.4R</code>（最近外屋 <code>~19</code> 格），<code>[19, 34)</code> 贴脸带由种子定额门控（整局最多保留 1 座原生近距村，重迁/补刷村一律 &ge;34 格）。</div>
    </div>

    <div class="kpi-grid" id="kpiGrid"></div>
  </header>

  <div class="controls-bar">
    <div class="ctrl-row">
      <div class="tab-group" id="seedTabs"></div>
    </div>
    <div class="ctrl-row">
      <div class="tab-group" id="modeFilters">
        <button class="tab-btn active" data-mfilter="all">全部 5 模式对照 (50张)</button>
        <button class="tab-btn" data-mfilter="mf_all">仅多基地 4 模式 (40张)</button>
        <button class="tab-btn" data-mfilter="Separated">仅分离 (2P+3P)</button>
        <button class="tab-btn" data-mfilter="Clustered">仅聚集 (2P+3P)</button>
        <button class="tab-btn" data-mfilter="2p">仅 2P (分离+聚集)</button>
        <button class="tab-btn" data-mfilter="3p">仅 3P (分离+聚集)</button>
        <button class="tab-btn" data-mfilter="close_doom">★ 仅看近距废墟 (&lt;34格)</button>
      </div>
      <div class="tab-group">
        <button class="tab-btn toggle-on" id="toggleMarkersBtn">◎ 显示基地标靶与供电/安全圈</button>
      </div>
    </div>
  </div>

  <div class="legend">
    <span><i class="dot" style="background:var(--p1)"></i>P1 指挥中心 (Blue)</span>
    <span><i class="dot" style="background:var(--p2)"></i>P2 指挥中心 (Green)</span>
    <span><i class="dot" style="background:var(--p3)"></i>P3 指挥中心 (Orange)</span>
    <span><i class="dot" style="border:1px solid rgba(89,200,240,0.85)"></i>内实线椭圆：R=14 初始供电圈</span>
    <span><i class="dot" style="border:1px dashed #fff"></i>外虚线椭圆：R=28 参照圈</span>
    <span><i class="dot" style="background:var(--amber)"></i>橙框卡片：触发 [19, 34) 原版近距废墟</span>
  </div>

  <div id="app"></div>
</div>

<div class="lightbox" id="lightbox">
  <div class="lb-toolbar" id="lbToolbar"></div>
  <div class="lb-stage" id="lbStage">
    <div class="lb-canvas" id="lbCanvas">
      <img id="lightboxImg" src="" alt="Panorama Zoom" />
      <div class="cc-overlay" id="lbOverlay"></div>
    </div>
  </div>
  <div class="lb-caption" id="lightboxCaption">滚轮缩放 (1×~6×) · 按住左键拖拽平移 · 左右方向键切换同种子不同模式 · ESC 关闭</div>
</div>

<script>
const DATA = __JSON_PAYLOAD__;

let activeSeed = "ALL";
let activeMFilter = "all";
let showMarkers = true;

function fmt(n) { return (n ?? 0).toLocaleString("en-US"); }

function ccPinCoords(cc, m) {
  const nCells = m.gridNCells || 512;
  const playableW = m.playableAreaWidth || 256;
  const sceneDx = (cc.x - cc.y) * 0.70710677;
  const sceneDy = (cc.x + cc.y - nCells) * 0.5;
  const px = 50 + (sceneDx / playableW) * 100;
  const py = 50 + (sceneDy / playableW) * 100;
  return {
    x: Math.max(2, Math.min(98, px)),
    y: Math.max(2, Math.min(98, py))
  };
}

function caseMinDoom(c) {
  let minD = 9999;
  (c.metrics.commandCenters || []).forEach(cc => {
    if (cc.nearestDoomDist >= 0 && cc.nearestDoomDist < minD) minD = cc.nearestDoomDist;
  });
  return minD;
}

function caseMinMtnCheb(c) {
  let minM = 999;
  (c.metrics.commandCenters || []).forEach(cc => {
    if (cc.minMountainCheb >= 0 && cc.minMountainCheb < minM) minM = cc.minMountainCheb;
  });
  return minM;
}

function renderKpis() {
  const allCases = DATA.flatMap(s => s.cases);
  const mfCases = allCases.filter(c => c.mode !== "vanilla");
  const vanCases = allCases.filter(c => c.mode === "vanilla");

  let totalMfCcs = 0;
  let embeddedMtnCount = 0;
  let minMfMtnCheb = 999;
  let minReach45 = 99999, minLandR14 = 99999;
  let connectedCases = 0;
  let zeroCorridorCases = 0;
  let totalRerolls = 0;
  let mfCloseDoomCases = 0;
  let minMfDoom = 9999;
  let vanCloseDoomCases = 0;
  let minVanDoom = 9999;
  let minMfZom = 9999, sumMfZom = 0, cntMfZom = 0;
  let minVanZom = 9999, sumVanZom = 0, cntVanZom = 0;

  mfCases.forEach(c => {
    const m = c.metrics;
    if (m.allCcsConnected) connectedCases++;
    if ((m.corridorsCarved || 0) === 0) zeroCorridorCases++;
    if ((m.rerollCount || 0) > 0) totalRerolls++;

    const md = caseMinDoom(c);
    if (md < minMfDoom) minMfDoom = md;
    if (md < 34.0) mfCloseDoomCases++;

    (m.commandCenters || []).forEach(cc => {
      totalMfCcs++;
      if (cc.nearestZombieDist > 0) {
        if (cc.nearestZombieDist < minMfZom) minMfZom = cc.nearestZombieDist;
        sumMfZom += cc.nearestZombieDist;
        cntMfZom++;
      }
      if (cc.minMountainCheb >= 0) {
        if (cc.minMountainCheb < minMfMtnCheb) minMfMtnCheb = cc.minMountainCheb;
        if (cc.minMountainCheb < 6) embeddedMtnCount++;
      }
      if ((cc.landReach45 || 0) < minReach45) minReach45 = cc.landReach45 || 0;
      if ((cc.landR14 || 0) < minLandR14) minLandR14 = cc.landR14 || 0;
    });
  });

  vanCases.forEach(c => {
    const md = caseMinDoom(c);
    if (md < minVanDoom) minVanDoom = md;
    if (md < 34.0) vanCloseDoomCases++;
    (c.metrics.commandCenters || []).forEach(cc => {
      if (cc.nearestZombieDist > 0) {
        if (cc.nearestZombieDist < minVanZom) minVanZom = cc.nearestZombieDist;
        sumVanZom += cc.nearestZombieDist;
        cntVanZom++;
      }
    });
  });

  const avgMfZom = cntMfZom > 0 ? (sumMfZom / cntMfZom).toFixed(1) : "—";
  const avgVanZom = cntVanZom > 0 ? (sumVanZom / cntVanZom).toFixed(1) : "—";

  document.getElementById("kpiGrid").innerHTML = `
    <div class="kpi">
      <div class="label">实机 2048px 全景样本</div>
      <div class="value">${allCases.length} 张</div>
      <div class="sub">10 种子 × (1P原版 + 2P/3P × 分离/聚集)</div>
    </div>
    <div class="kpi">
      <div class="label">山体穿模 / 嵌山基地数</div>
      <div class="value ${embeddedMtnCount === 0 ? "ok" : "bad"}">${embeddedMtnCount} / ${totalMfCcs} 座</div>
      <div class="sub">最近山体格 Chebyshev &ge; ${minMfMtnCheb} 格 (安全线 &ge;6)</div>
    </div>
    <div class="kpi">
      <div class="label">最近僵尸距 (对齐原版)</div>
      <div class="value ok">均 ${avgMfZom}g (最贴 ${minMfZom.toFixed(1)}g)</div>
      <div class="sub">1P原版: 均 ${avgVanZom}g (最贴 ${minVanZom.toFixed(1)}g)</div>
    </div>
    <div class="kpi">
      <div class="label">全基地连通 &amp; 防荒岛漏斗</div>
      <div class="value ${connectedCases === mfCases.length ? "ok" : "bad"}">${connectedCases} / ${mfCases.length} 局</div>
      <div class="sub">最小 45步陆地 ${minReach45} 格 · R14 最小 ${minLandR14} 格</div>
    </div>
    <div class="kpi">
      <div class="label">纯天然无凿路率</div>
      <div class="value ok">${zeroCorridorCases} / ${mfCases.length} 局</div>
      <div class="sub">0 人工穿山隧道 · 极端重摇 ${totalRerolls} 次</div>
    </div>
    <div class="kpi">
      <div class="label">[19, 34) 近距废墟命中率</div>
      <div class="value warn">${mfCloseDoomCases} / ${mfCases.length} 局 (${((mfCloseDoomCases / Math.max(1, mfCases.length)) * 100).toFixed(0)}%)</div>
      <div class="sub">多基地最近 ${minMfDoom.toFixed(1)}g | 1P原版 ${vanCloseDoomCases}/10 局 (最近 ${minVanDoom.toFixed(1)}g)</div>
    </div>
  `;
}

function renderSeedTabs() {
  const el = document.getElementById("seedTabs");
  const items = [{ key: "ALL", label: "全部 10 张地图", flag: "" }];
  DATA.forEach(s => {
    const mfClose = s.cases.some(c => c.mode !== "vanilla" && caseMinDoom(c) < 34.0);
    const hasPocket = s.cases.some(c => c.mode !== "vanilla" && (c.metrics.commandCenters || []).some(cc => cc.landR14 < 185));
    let flag = "";
    if (mfClose) flag += `<span class="seed-flag">近废墟</span>`;
    if (hasPocket) flag += `<span class="seed-flag">窄谷</span>`;
    items.push({ key: String(s.mapIndex), label: `#${s.mapIndex} (${s.requestedSeed})`, flag });
  });

  el.innerHTML = items.map(it =>
    `<button class="tab-btn ${activeSeed === it.key ? "active" : ""}" data-seed="${it.key}">${it.label}${it.flag}</button>`
  ).join("");

  el.querySelectorAll("button").forEach(btn => {
    btn.addEventListener("click", () => {
      activeSeed = btn.dataset.seed;
      renderSeedTabs();
      renderMain();
    });
  });
}

function renderOverlayHtml(c) {
  const m = c.metrics;
  const playableW = m.playableAreaWidth || 256;
  const ccs = m.commandCenters || [];

  const r14Rx = ((14 * 0.70710677) / playableW) * 100;
  const r14Ry = ((14 * 0.5) / playableW) * 100;
  const r28Rx = ((28 * 0.70710677) / playableW) * 100;
  const r28Ry = ((28 * 0.5) / playableW) * 100;

  const svgElems = [];
  ccs.forEach(cc => {
    const pos = ccPinCoords(cc, m);
    const col = cc.index === 1 ? "#1e90ff" : (cc.index === 2 ? "#00ff7f" : "#ff9f43");
    svgElems.push(`<ellipse cx="${pos.x.toFixed(2)}" cy="${pos.y.toFixed(2)}" rx="${r28Rx.toFixed(2)}" ry="${r28Ry.toFixed(2)}" fill="none" stroke="${col}" stroke-opacity="0.55" stroke-width="0.35" stroke-dasharray="1.1 0.8" />`);
    svgElems.push(`<ellipse cx="${pos.x.toFixed(2)}" cy="${pos.y.toFixed(2)}" rx="${r14Rx.toFixed(2)}" ry="${r14Ry.toFixed(2)}" fill="rgba(89,200,240,0.05)" stroke="rgba(89,200,240,0.85)" stroke-width="0.35" />`);
  });

  if (ccs.length >= 2) {
    for (let i = 0; i < ccs.length; i++) {
      for (let j = i + 1; j < ccs.length; j++) {
        const a = ccs[i], b = ccs[j];
        const pa = ccPinCoords(a, m), pb = ccPinCoords(b, m);
        const dist = Math.hypot(a.x - b.x, a.y - b.y).toFixed(0);
        const mx = (pa.x + pb.x) / 2, my = (pa.y + pb.y) / 2;
        svgElems.push(`<line x1="${pa.x.toFixed(2)}" y1="${pa.y.toFixed(2)}" x2="${pb.x.toFixed(2)}" y2="${pb.y.toFixed(2)}" stroke="rgba(240,201,117,0.82)" stroke-width="0.4" stroke-dasharray="1.0 0.8" />`);
        svgElems.push(`<rect x="${(mx - 4.2).toFixed(2)}" y="${(my - 2.2).toFixed(2)}" width="8.4" height="4.4" rx="1.1" fill="rgba(10,12,17,0.86)" stroke="rgba(240,201,117,0.65)" stroke-width="0.25"/>`);
        svgElems.push(`<text x="${mx.toFixed(2)}" y="${(my + 0.9).toFixed(2)}" text-anchor="middle" fill="#f0c975" font-size="2.6" font-weight="700">${dist}g</text>`);
      }
    }
  }

  const linesSvg = `<svg class="overlay-lines" viewBox="0 0 100 100" preserveAspectRatio="none">${svgElems.join("")}</svg>`;
  const pins = ccs.map(cc => {
    const pos = ccPinCoords(cc, m);
    const col = cc.index === 1 ? "var(--p1)" : (cc.index === 2 ? "var(--p2)" : "var(--p3)");
    return `
      <div class="cc-pin" style="left:${pos.x.toFixed(2)}%;top:${pos.y.toFixed(2)}%;">
        <div class="core" style="background:${col}"></div>
        <div class="lbl" style="border-color:${col}">P${cc.index} (${cc.x},${cc.y})</div>
      </div>
    `;
  }).join("");

  return linesSvg + pins;
}

function matchModeFilter(c) {
  if (activeMFilter === "all") return true;
  if (activeMFilter === "mf_all") return c.mode !== "vanilla";
  if (activeMFilter === "Separated") return c.spawnMode === "Separated";
  if (activeMFilter === "Clustered") return c.spawnMode === "Clustered";
  if (activeMFilter === "2p") return c.playerCount === 2;
  if (activeMFilter === "3p") return c.playerCount === 3;
  if (activeMFilter === "close_doom") return caseMinDoom(c) < 34.0;
  return true;
}

function renderCaseTable(cases) {
  const rows = [];
  cases.forEach(c => {
    const m = c.metrics;
    const isVan = c.mode === "vanilla";
    (m.commandCenters || []).forEach((cc, idx) => {
      const col = cc.index === 1 ? "var(--p1)" : (cc.index === 2 ? "var(--p2)" : "var(--p3)");
      let modePill = "";
      if (idx === 0) {
        if (isVan) {
          modePill = `<span class="pill pill-1p">1P 原版 (256g)</span>`;
        } else {
          modePill = `<span class="pill ${c.playerCount >= 3 ? "pill-3p" : "pill-2p"}">${c.playerCount}P (${m.survivalNCells}g)</span> <span class="pill ${c.spawnMode === "Clustered" ? "pill-cls" : "pill-sep"}">${c.spawnMode === "Clustered" ? "聚集" : "分离"}</span>`;
        }
      } else {
        modePill = `<span style="color:var(--muted);font-size:11px;">↳ 同局基地 P${cc.index}</span>`;
      }

      const mtnCheb = cc.minMountainCheb >= 0 ? `${cc.minMountainCheb} 格 (${cc.minMountainDist}g)` : "无山";
      const mtnBadge = (!isVan && cc.minMountainCheb >= 0)
        ? (cc.minMountainCheb >= 6 ? `<span class="badge b-ok">零穿模</span>` : `<span class="badge b-bad">过近</span>`)
        : "";

      const r14Badge = cc.landR14 < 180 ? `<span class="badge b-info">窄口谷</span>` : `<span class="badge b-ok">开阔</span>`;
      const r45Badge = cc.landReach45 >= 450 ? `<span class="badge b-ok">畅通</span>` : `<span class="badge b-warn">偏小</span>`;

      const dDist = (cc.nearestDoomDist !== undefined && cc.nearestDoomDist >= 0) ? `${cc.nearestDoomDist} 格` : "—";
      let dBadge = "";
      if (cc.nearestDoomDist !== undefined && cc.nearestDoomDist >= 0) {
        if (cc.nearestDoomDist < 19.0) dBadge = `<span class="badge b-bad">&lt;19超近</span>`;
        else if (cc.nearestDoomDist < 34.0) dBadge = `<span class="badge b-warn">原版近距配额</span>`;
        else dBadge = `<span class="badge b-ok">&ge;34常规</span>`;
      }

      const genNotes = idx === 0
        ? (isVan
            ? "原版单人参照"
            : `走廊:${m.corridorsCarved || 0} · 配额签:${m.closeDoomQuotaRolled ? (m.closeDoomExempted ? "命中保留" : "签开无近村") : "常规"} · ${m.mutationTendency}`)
        : "—";

      rows.push(`
        <tr>
          <td>${modePill}</td>
          <td><span class="dot" style="background:${col}"></span> <strong>P${cc.index}</strong> (${cc.x}, ${cc.y})</td>
          <td>${isVan ? "—" : cc.minOtherCcDist + " 格"}</td>
          <td>${mtnCheb}${mtnBadge}</td>
          <td>${fmt(cc.landR14)} 格${r14Badge}</td>
          <td>${fmt(cc.landReach45)} 格 (空地${fmt(cc.walkOpen45)})${r45Badge}</td>
          <td>木${fmt(cc.trees16)} · 石${fmt(cc.stone24)} · 铁${fmt(cc.iron48)} · 油${cc.oil48}</td>
          <td>${cc.nearestZombieDist} 格</td>
          <td>${dDist}${dBadge}</td>
          <td>${genNotes}</td>
        </tr>
      `);
    });
  });

  return `
    <table class="metrics">
      <thead>
        <tr>
          <th>人数与出生模式</th>
          <th>基地坐标</th>
          <th>友军间距</th>
          <th>最近山体距</th>
          <th>R&le;14 供电陆地</th>
          <th>&le;45步连通陆地 (防荒岛)</th>
          <th>周边可达资源</th>
          <th>最近僵尸</th>
          <th>最近恶魔村外屋</th>
          <th>生成器诊断状态</th>
        </tr>
      </thead>
      <tbody>${rows.join("")}</tbody>
    </table>
  `;
}

const ALL_CASES_BY_ID = {};
const SEED_CASES_MAP = {};
DATA.forEach(s => {
  SEED_CASES_MAP[s.mapIndex] = s.cases;
  s.cases.forEach(c => {
    c._mapIndex = s.mapIndex;
    c._cnName = s.cnName;
    ALL_CASES_BY_ID[c.id] = c;
  });
});

function renderMain() {
  const app = document.getElementById("app");
  const seeds = activeSeed === "ALL" ? DATA : DATA.filter(s => String(s.mapIndex) === activeSeed);

  const blocks = seeds.map(s => {
    const filtered = s.cases.filter(matchModeFilter);
    if (filtered.length === 0) return "";

    const quotaRolled = s.cases.some(c => c.mode !== "vanilla" && c.metrics.closeDoomQuotaRolled);
    const cards = filtered.map(c => {
      const m = c.metrics;
      const isVan = c.mode === "vanilla";
      const minD = caseMinDoom(c);
      const minM = caseMinMtnCheb(c);
      const hasCloseDoom = minD < 34.0;
      const pillClass = isVan ? "pill-1p" : (c.playerCount >= 3 ? "pill-3p" : "pill-2p");

      return `
        <div class="pano-box ${hasCloseDoom ? "highlight-doom" : ""}">
          <div class="pano-bar">
            <span><strong>${c.configLabel}</strong> · <code>${m.survivalNCells}×${m.survivalNCells}</code></span>
            <div class="pills-row">
              <span class="pill ${pillClass}">${c.playerCount}P</span>
              ${!isVan ? `<span class="pill ${c.spawnMode === "Clustered" ? "pill-cls" : "pill-sep"}">${c.spawnMode}</span>` : ""}
              ${hasCloseDoom ? `<span class="pill pill-doom">近废墟 ${minD.toFixed(1)}g</span>` : ""}
            </div>
          </div>
          <div class="pano-img-wrap" data-case="${c.id}">
            <img src="${c.image}" loading="lazy" alt="${c.id}" />
            <div class="cc-overlay ${showMarkers ? "" : "hidden"}">${renderOverlayHtml(c)}</div>
            <span class="zoom-hint">点击 2048px 缩放检视基地</span>
          </div>
          <div class="pano-foot">
            <span>山距: <strong style="color:${minM >= 6 || isVan ? "var(--green)" : "var(--red)"}">${minM < 900 ? minM + "g" : "无山"}</strong></span>
            <span>最近废墟: <strong style="color:${hasCloseDoom ? "var(--amber)" : "var(--text)"}">${minD < 9000 ? minD.toFixed(1) + "g" : "—"}</strong></span>
            <span>总怪: <strong>${fmt(m.zombiesTotal)}</strong></span>
            <span>${isVan ? "单人基线" : `走廊:${m.corridorsCarved || 0} · 连通:${m.allCcsConnected ? "YES" : "NO"}`}</span>
          </div>
        </div>
      `;
    }).join("");

    return `
      <section class="scenario-card">
        <div class="sc-head">
          <div>
            <h2 class="sc-title">${s.cnName}</h2>
            <div class="sc-meta">
              同种子 <code>${s.requestedSeed}</code> 横向对比 · 废墟近距配额签: <strong>${quotaRolled ? "★ 本种子开启 [19, 34) 原生近距豁免权 (最多 1 座)" : "未开启 (全员维持 >=34 格常规安全线)"}</strong>
            </div>
          </div>
        </div>
        <div class="pano-grid">${cards}</div>
        ${renderCaseTable(filtered)}
      </section>
    `;
  }).join("");

  app.innerHTML = blocks || `<div class="scenario-card">当前筛选条件下没有匹配的样本，请切换上方筛选按钮。</div>`;

  document.querySelectorAll(".pano-img-wrap[data-case]").forEach(el => {
    el.addEventListener("click", () => openLightbox(el.dataset.case));
  });
}

/* Zoomable & Base-Focusing Lightbox */
let currentLbCase = null;
let lbZoom = 1;
let lbPanX = 0;
let lbPanY = 0;
let isDragging = false;
let dragStartX = 0, dragStartY = 0;

const lb = document.getElementById("lightbox");
const lbStage = document.getElementById("lbStage");
const lbCanvas = document.getElementById("lbCanvas");
const lbImg = document.getElementById("lightboxImg");
const lbOv = document.getElementById("lbOverlay");
const lbToolbar = document.getElementById("lbToolbar");
const lbCaption = document.getElementById("lightboxCaption");

function applyLbTransform() {
  const rect = lbStage.getBoundingClientRect();
  const maxPanX = 0, minPanX = rect.width * (1 - lbZoom);
  const maxPanY = 0, minPanY = rect.height * (1 - lbZoom);
  lbPanX = Math.min(maxPanX, Math.max(minPanX, lbPanX));
  lbPanY = Math.min(maxPanY, Math.max(minPanY, lbPanY));
  lbCanvas.style.transform = `translate(${lbPanX}px, ${lbPanY}px) scale(${lbZoom})`;
}

function focusOnPercent(px, py, targetZoom) {
  const rect = lbStage.getBoundingClientRect();
  lbZoom = targetZoom;
  lbPanX = rect.width * 0.5 - (px / 100) * rect.width * lbZoom;
  lbPanY = rect.height * 0.5 - (py / 100) * rect.height * lbZoom;
  applyLbTransform();
}

function openLightbox(caseId) {
  const c = ALL_CASES_BY_ID[caseId];
  if (!c) return;
  currentLbCase = c;
  lbImg.src = c.image;
  lbOv.innerHTML = renderOverlayHtml(c);
  lbOv.classList.toggle("hidden", !showMarkers);
  lb.classList.add("open");

  lbZoom = 1;
  lbPanX = 0;
  lbPanY = 0;
  applyLbTransform();

  const siblings = SEED_CASES_MAP[c._mapIndex] || [];
  const modeBtns = siblings.map(sc =>
    `<button class="lb-btn ${sc.id === c.id ? "active" : ""}" data-switch="${sc.id}">${sc.configLabel}</button>`
  ).join("");

  const ccs = c.metrics.commandCenters || [];
  const focusBtns = ccs.map(cc => {
    const pos = ccPinCoords(cc, c.metrics);
    return `<button class="lb-btn" data-fx="${pos.x}" data-fy="${pos.y}">🔍 聚焦 P${cc.index} (山距${cc.minMountainCheb}g/废墟${cc.nearestDoomDist}g)</button>`;
  }).join("");

  lbToolbar.innerHTML = `
    ${modeBtns}
    <span style="color:var(--border)">|</span>
    <button class="lb-btn" id="lbResetZoom">1× 全图</button>
    ${focusBtns}
    <button class="lb-btn" id="lbCloseBtn" style="background:var(--red);color:#fff;border-color:var(--red);">✕ 关闭</button>
  `;

  lbCaption.textContent = `${c._cnName} · ${c.configLabel} (${c.metrics.survivalNCells}×${c.metrics.survivalNCells}) — 滚轮无级缩放 / 拖拽检视细节 / 左右键切换同种子模式`;

  lbToolbar.querySelectorAll("button[data-switch]").forEach(b => {
    b.addEventListener("click", () => openLightbox(b.dataset.switch));
  });
  lbToolbar.querySelectorAll("button[data-fx]").forEach(b => {
    b.addEventListener("click", () => focusOnPercent(parseFloat(b.dataset.fx), parseFloat(b.dataset.fy), 3.6));
  });
  document.getElementById("lbResetZoom").addEventListener("click", () => {
    lbZoom = 1; lbPanX = 0; lbPanY = 0; applyLbTransform();
  });
  document.getElementById("lbCloseBtn").addEventListener("click", () => lb.classList.remove("open"));
}

lbStage.addEventListener("wheel", (e) => {
  e.preventDefault();
  const rect = lbStage.getBoundingClientRect();
  const mx = e.clientX - rect.left;
  const my = e.clientY - rect.top;
  const prevZoom = lbZoom;
  const factor = e.deltaY < 0 ? 1.25 : 0.8;
  lbZoom = Math.max(1, Math.min(6.5, lbZoom * factor));
  lbPanX = mx - ((mx - lbPanX) / prevZoom) * lbZoom;
  lbPanY = my - ((my - lbPanY) / prevZoom) * lbZoom;
  applyLbTransform();
}, { passive: false });

lbStage.addEventListener("mousedown", (e) => {
  if (e.button !== 0) return;
  isDragging = true;
  lbStage.classList.add("dragging");
  dragStartX = e.clientX - lbPanX;
  dragStartY = e.clientY - lbPanY;
});
window.addEventListener("mousemove", (e) => {
  if (!isDragging) return;
  lbPanX = e.clientX - dragStartX;
  lbPanY = e.clientY - dragStartY;
  applyLbTransform();
});
window.addEventListener("mouseup", () => {
  isDragging = false;
  lbStage.classList.remove("dragging");
});

lb.addEventListener("click", (e) => { if (e.target === lb) lb.classList.remove("open"); });
window.addEventListener("keydown", (e) => {
  if (!lb.classList.contains("open")) return;
  if (e.key === "Escape") { lb.classList.remove("open"); return; }
  if ((e.key === "ArrowLeft" || e.key === "ArrowRight") && currentLbCase) {
    const siblings = SEED_CASES_MAP[currentLbCase._mapIndex] || [];
    const idx = siblings.findIndex(x => x.id === currentLbCase.id);
    if (idx >= 0 && siblings.length > 1) {
      const nextIdx = (idx + (e.key === "ArrowRight" ? 1 : siblings.length - 1)) % siblings.length;
      openLightbox(siblings[nextIdx].id);
    }
  }
});

document.querySelectorAll("#modeFilters button").forEach(btn => {
  btn.addEventListener("click", () => {
    document.querySelectorAll("#modeFilters button").forEach(b => b.classList.remove("active"));
    btn.classList.add("active");
    activeMFilter = btn.dataset.mfilter;
    renderMain();
  });
});

const toggleBtn = document.getElementById("toggleMarkersBtn");
toggleBtn.addEventListener("click", () => {
  showMarkers = !showMarkers;
  toggleBtn.classList.toggle("toggle-on", showMarkers);
  toggleBtn.textContent = showMarkers ? "◎ 显示基地标靶与供电/安全圈" : "○ 已隐藏基地标靶圈";
  document.querySelectorAll(".cc-overlay").forEach(ov => ov.classList.toggle("hidden", !showMarkers));
});

renderKpis();
renderSeedTabs();
renderMain();
</script>
</body>
</html>
'@

$finalHtml = $html.Replace("__JSON_PAYLOAD__", $rawJson)
Set-Content -Path $OutputHtmlPath -Value $finalHtml -Encoding UTF8
Write-Host "Generated 10-map 900% trial HTML showcase: $OutputHtmlPath ($([Math]::Round((Get-Item $OutputHtmlPath).Length / 1024.0, 1)) KB)"
