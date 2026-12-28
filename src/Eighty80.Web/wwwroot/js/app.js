(function () {
  "use strict";
  var doc = document, html = doc.documentElement, THEME_KEY = "eighty80_theme";
  function $(s, r) { return (r || doc).querySelector(s); }
  function $$(s, r) { return (r || doc).querySelectorAll(s); }
  function toggleCls(el, cls, on) { el.classList.toggle(cls, on); }

  function applyTheme(mode) {
    var dark = mode === "dark" || (mode !== "light" && window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches);
    toggleCls(html, "dark", dark);
  }

  function initTheme() {
    var saved = null;
    try { saved = localStorage.getItem(THEME_KEY); } catch (_) {}
    applyTheme(saved);
    doc.addEventListener("click", function (e) {
      if (!e.target.closest("[data-theme-toggle]")) return;
      var next = html.classList.contains("dark") ? "light" : "dark";
      applyTheme(next);
      try { localStorage.setItem(THEME_KEY, next); } catch (_) {}
    });
  }

  function initHtmxCsrf() {
    doc.body.addEventListener("htmx:configRequest", function (evt) {
      var meta = $('meta[name="csrf-token"]');
      if (meta && meta.content) evt.detail.headers["RequestVerificationToken"] = meta.content;
    });
  }

  function initCopyButtons() {
    doc.addEventListener("click", function (e) {
      var btn = e.target.closest("[data-copy-target],[data-copy-text]");
      if (!btn) return;
      var text = btn.getAttribute("data-copy-text");
      if (!text) {
        var sel = btn.getAttribute("data-copy-target");
        var target = sel ? $(sel) : null;
        if (!target) return;
        text = target.value !== undefined ? target.value : target.textContent;
      }
      if (!text || !navigator.clipboard) return;
      navigator.clipboard.writeText(text.trim()).then(function () {
        var orig = btn.textContent;
        btn.textContent = "Copied";
        setTimeout(function () { btn.textContent = orig; }, 1200);
      }).catch(function () {});
    });
  }

  function initManageLinkBanner() {
    var banner = $("[data-manage-link-banner]");
    if (!banner) return;
    var endpointId = banner.getAttribute("data-endpoint-id");
    if (!endpointId) return;
    var key = "eighty80_once_manage_" + endpointId, url = null;
    try { url = sessionStorage.getItem(key); } catch (_) {}
    if (!url) return;
    banner.classList.remove("hidden");
    var input = $("[data-manage-link-input]", banner);
    if (input) input.value = url;
    var copyBtn = $("[data-manage-link-copy]", banner);
    if (copyBtn) copyBtn.setAttribute("data-copy-text", url);
    var dlBtn = $("[data-manage-link-download]", banner);
    if (dlBtn) {
      dlBtn.addEventListener("click", function () {
        var content = "8080.sh One-Time Manage Link\nEndpoint ID: " + endpointId + "\nManage URL: " + url + "\n\nKeep this safe. Only the SHA-256 hash is stored on the server.\n";
        var a = doc.createElement("a");
        a.href = URL.createObjectURL(new Blob([content], { type: "text/plain;charset=utf-8" }));
        a.download = "8080sh-manage-link-" + endpointId.slice(0, 8) + ".txt";
        doc.body.appendChild(a); a.click(); a.remove();
        setTimeout(function () { URL.revokeObjectURL(a.href); }, 2000);
      });
    }
    var dis = $("[data-manage-link-dismiss]", banner);
    if (dis) {
      dis.addEventListener("click", function () {
        banner.classList.add("hidden");
        try { sessionStorage.removeItem(key); } catch (_) {}
      });
    }
  }

  function initRuleCounter() {
    var vague = ["important", "urgent", "errors", "error", "problems", "problem", "issues", "anything", "bad", "stuff"];
    function update(el) {
      var id = el.getAttribute("data-rule-counter");
      var cnt = id ? $('[data-rule-count-for="' + id + '"]') : null;
      var warn = id ? $('[data-rule-warn-for="' + id + '"]') : null;
      var val = el.value || "";
      if (cnt) cnt.textContent = val.length + " / 200";
      if (!warn) return;
      var t = val.trim().toLowerCase();
      if (t.length > 0 && (t.length < 12 || vague.indexOf(t) >= 0)) {
        warn.textContent = "Rule looks vague. Name a field, threshold, or event condition.";
        warn.classList.remove("hidden");
      } else {
        warn.textContent = "";
        warn.classList.add("hidden");
      }
    }
    $$("[data-rule-counter]").forEach(update);
    doc.addEventListener("input", function (e) {
      if (e.target && e.target.matches("[data-rule-counter]")) update(e.target);
    });
  }

  function initDrawer() {
    var drawer = $("#event-drawer"), backdrop = $("#event-drawer-backdrop"), body = $("#event-drawer-body");
    if (!drawer || !backdrop || !body) return;
    var last = null;
    function open() {
      drawer.classList.remove("hidden"); backdrop.classList.remove("hidden");
      drawer.setAttribute("aria-hidden", "false");
      var c = $("[data-drawer-close]", drawer); if (c) c.focus();
    }
    function close() {
      drawer.classList.add("hidden"); backdrop.classList.add("hidden");
      drawer.setAttribute("aria-hidden", "true");
      if (last && last.focus) { last.focus(); last = null; }
    }
    doc.addEventListener("click", function (e) {
      var trg = e.target.closest("[data-drawer-trigger]");
      if (trg) last = trg;
      if (e.target.closest("[data-drawer-close]") || e.target === backdrop) close();
    });
    doc.addEventListener("keydown", function (e) {
      if (e.key === "Escape" && !drawer.classList.contains("hidden")) close();
    });
    doc.body.addEventListener("htmx:afterSwap", function (evt) {
      if (evt.detail && evt.detail.target === body) open();
    });
  }

  function initTabs() {
    doc.addEventListener("click", function (e) {
      var tab = e.target.closest("[data-tab-target]");
      if (!tab) return;
      var group = tab.getAttribute("data-tab-group"), tid = tab.getAttribute("data-tab-target");
      if (!group || !tid) return;
      $$('[data-tab-group="' + group + '"]').forEach(function (t) {
        var on = t === tab;
        t.setAttribute("aria-selected", on ? "true" : "false");
        toggleCls(t, "border-accent", on); toggleCls(t, "text-text", on);
        toggleCls(t, "text-text-2", !on); toggleCls(t, "border-transparent", !on);
      });
      $$('[data-tab-panel="' + group + '"]').forEach(function (p) {
        toggleCls(p, "hidden", p.id !== tid);
      });
    });
  }

  function initPlayground() {
    var root = $("[data-playground]");
    if (!root) return;
    var payloadIn = $("#pg-payload", root), ruleIn = $("#pg-rule", root), presetIn = $("#pg-preset", root), modeIn = $("#pg-rule-mode", root);
    var cPreset = $("#pg-create-preset"), cRule = $("#pg-create-rule"), cMode = $("#pg-create-mode");
    var form = $("#pg-form", root), runBtn = $("#pg-run-btn", root), pill = $("#pg-provider-pill", root);
    var badge = $("#pg-route-badge", root), demo = $("#pg-demo-badge", root), scoreEl = $("#pg-score-num", root);
    var meter = $("#pg-meter-svg", root), fill = $("#pg-meter-fill", root), verdict = $("#pg-verdict", root), simNote = $("#pg-sim-note", root);
    var preview = $("#pg-alert-preview", root), card = $("#pg-alert-card", root), aTitle = $("#pg-alert-title", root);
    var aFields = $("#pg-alert-fields", root), aFoot = $("#pg-alert-footer", root);
    var qCard = $("#pg-quarantine-card", root), qMeta = $("#pg-quarantine-meta", root);
    var meta = $("#pg-meta", root), scrubbed = $("#pg-scrubbed-json", root), err = $("#pg-error", root);
    var activeBtn = $('[data-preset-btn][aria-pressed="true"]', root), edited = false;

    function syncCreate() {
      if (cPreset && presetIn) cPreset.value = presetIn.value;
      if (cRule && ruleIn) cRule.value = ruleIn.value;
      if (cMode && modeIn) cMode.value = modeIn.value;
    }

    function setActiveBtn(sel) {
      activeBtn = sel;
      $$("[data-preset-btn]", root).forEach(function (b) {
        var on = b === sel;
        b.setAttribute("aria-pressed", on ? "true" : "false");
        toggleCls(b, "border-accent", on); toggleCls(b, "bg-surface-2", on); toggleCls(b, "font-medium", on); toggleCls(b, "text-text", on);
        toggleCls(b, "border-border", !on); toggleCls(b, "bg-surface", !on); toggleCls(b, "text-text-2", !on);
      });
    }

    function setMode(mode, applyDefault) {
      var m = mode === "rules" ? "rules" : "ai";
      if (modeIn) modeIn.value = m;
      $$("[data-rule-mode-btn]", root).forEach(function (b) {
        var on = b.getAttribute("data-rule-mode-btn") === m;
        b.setAttribute("aria-pressed", on ? "true" : "false");
        toggleCls(b, "bg-surface", on); toggleCls(b, "text-text", on); toggleCls(b, "font-medium", on); toggleCls(b, "text-text-2", !on);
      });
      if (applyDefault && activeBtn && ruleIn && !edited) {
        ruleIn.value = activeBtn.getAttribute(m === "rules" ? "data-det-rule" : "data-ai-rule") || "";
        ruleIn.dispatchEvent(new Event("input", { bubbles: true }));
      }
      syncCreate();
    }

    function selectPreset(btn) {
      var tpl = $("#tpl-preset-" + btn.getAttribute("data-preset-key"));
      if (!tpl) return;
      edited = false;
      setActiveBtn(btn);
      if (presetIn) presetIn.value = btn.getAttribute("data-source-preset") || "generic";
      if (payloadIn) payloadIn.value = tpl.textContent.trim();
      var m = modeIn ? modeIn.value : "ai";
      if (ruleIn) {
        ruleIn.value = btn.getAttribute(m === "rules" ? "data-det-rule" : "data-ai-rule") || "";
        ruleIn.dispatchEvent(new Event("input", { bubbles: true }));
      }
      syncCreate();
    }

    function render(d) {
      if (err) err.classList.add("hidden");
      var s = Math.max(0, Math.min(1, Number(d.score || 0)));
      var r = String(d.route || "quarantined").toLowerCase();
      var rl = r.charAt(0).toUpperCase() + r.slice(1);
      if (pill) pill.textContent = d.provider + " · " + d.latencyMs + " ms";
      if (scoreEl) scoreEl.textContent = s.toFixed(2);
      if (badge) { badge.textContent = rl; badge.className = "inline-flex items-center rounded border px-2 py-0.5 font-mono text-xs font-medium route-badge-" + r; }
      if (demo) toggleCls(demo, "hidden", !d.isSimulated);
      if (fill) {
        fill.setAttribute("width", (s * 240).toFixed(1));
        fill.setAttribute("class", "svg-meter-fill svg-bar-" + (r === "forwarded" ? "forwarded" : r === "review" ? "review" : "quarantined"));
      }
      if (meter) { meter.setAttribute("aria-valuenow", s.toFixed(2)); meter.setAttribute("aria-valuetext", "Score " + s.toFixed(2) + " of 1.00 (" + r + ")"); }
      if (verdict) verdict.textContent = d.verdict + (d.reason ? " " + d.reason : "");
      if (simNote) {
        if (d.isSimulated && d.simulationNote) { simNote.textContent = d.simulationNote; simNote.classList.remove("hidden"); }
        else simNote.classList.add("hidden");
      }
      if (r === "quarantined") {
        if (preview) preview.classList.add("hidden");
        if (qCard) qCard.classList.remove("hidden");
        if (qMeta) qMeta.textContent = (d.sourceLabel || "event") + " · " + (d.redactionCount || 0) + " redactions";
      } else {
        if (qCard) qCard.classList.add("hidden");
        if (preview) preview.classList.remove("hidden");
        if (aTitle) aTitle.textContent = (d.sourceLabel || "webhook") + " · " + rl;
        if (aFields) {
          aFields.textContent = "";
          (d.summaryFields || []).slice(0, 5).forEach(function (f) {
            var row = doc.createElement("div"); row.textContent = f.key + ": " + f.value; aFields.appendChild(row);
          });
        }
        if (aFoot) aFoot.textContent = "Score " + s.toFixed(2) + " · " + rl + " · 8080.sh";
      }
      if (meta) meta.textContent = (d.redactionCount || 0) + " redactions · " + d.latencyMs + " ms · provider: " + d.provider;
      if (scrubbed) {
        try { scrubbed.textContent = JSON.stringify(JSON.parse(d.cleanedPayload || "{}"), null, 2); }
        catch (_) { scrubbed.textContent = d.cleanedPayload || "{}"; }
      }
    }

    function runScore() {
      var ts = form ? $('[name="cf-turnstile-response"]', form) : null;
      var body = {
        preset: presetIn ? presetIn.value : "stripe",
        ruleText: ruleIn ? ruleIn.value : "",
        payloadJson: payloadIn ? payloadIn.value : "{}",
        ruleMode: modeIn ? modeIn.value : "ai",
        turnstileToken: ts ? ts.value : ""
      };
      syncCreate();
      if (runBtn) runBtn.disabled = true;
      if (pill) pill.textContent = "scoring…";
      fetch("/api/v1/playground/run", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) })
        .then(function (r) { return r.json().then(function (d) { return { ok: r.ok, status: r.status, data: d }; }); })
        .then(function (res) {
          if (!res.ok) {
            if (err) { err.textContent = (res.data && res.data.error) || ("Error " + res.status); err.classList.remove("hidden"); }
            if (pill) pill.textContent = "error";
            return;
          }
          render(res.data);
        })
        .catch(function () {
          if (err) { err.textContent = "Network error while scoring payload."; err.classList.remove("hidden"); }
          if (pill) pill.textContent = "error";
        })
        .finally(function () { if (runBtn) runBtn.disabled = false; });
    }

    if (ruleIn) ruleIn.addEventListener("input", function () { edited = true; syncCreate(); });
    root.addEventListener("click", function (e) {
      var pBtn = e.target.closest("[data-preset-btn]"); if (pBtn) { selectPreset(pBtn); return; }
      var mBtn = e.target.closest("[data-rule-mode-btn]"); if (mBtn) { setMode(mBtn.getAttribute("data-rule-mode-btn"), true); return; }
      var chBtn = e.target.closest("[data-preview-channel]");
      if (chBtn && card) {
        card.className = "border-l-2 pl-2.5 space-y-1 alert-card-" + chBtn.getAttribute("data-preview-channel");
        $$("[data-preview-channel]", root).forEach(function (b) {
          var on = b === chBtn;
          b.setAttribute("aria-selected", on ? "true" : "false");
          toggleCls(b, "border-accent", on); toggleCls(b, "bg-surface-2", on); toggleCls(b, "text-text", on);
          toggleCls(b, "border-transparent", !on); toggleCls(b, "text-text-2", !on);
        });
      }
    });
    if (form) form.addEventListener("submit", function (e) { e.preventDefault(); runScore(); });
    var cf = $("#pg-create-form"); if (cf) cf.addEventListener("submit", syncCreate);
    doc.addEventListener("click", function (e) {
      var ex = e.target.closest("[data-test-example]"); if (!ex) return;
      var tpl = $("#" + ex.getAttribute("data-example-payload-id")); if (!tpl) return;
      edited = true; setActiveBtn(null);
      if (presetIn) presetIn.value = ex.getAttribute("data-example-preset") || "generic";
      if (payloadIn) payloadIn.value = tpl.textContent.trim();
      setMode("ai", false);
      if (ruleIn) { ruleIn.value = ex.getAttribute("data-example-rule") || ""; ruleIn.dispatchEvent(new Event("input", { bubbles: true })); }
      syncCreate();
      root.scrollIntoView({ behavior: "smooth", block: "start" });
      runScore();
    });
    runScore();
  }

  function initSse() {
    var el = $("[data-sse-url]");
    if (!el || typeof EventSource === "undefined") return;
    var statusEl = $("[data-sse-status]"), feedEl = $("[data-sse-events]");
    var es = new EventSource(el.getAttribute("data-sse-url"));
    es.addEventListener("ping", function () { if (statusEl) statusEl.textContent = "Connected · waiting for events"; });
    es.addEventListener("event", function (evt) {
      if (statusEl) statusEl.textContent = "Live event received";
      if (!feedEl) return;
      try {
        var d = JSON.parse(evt.data), item = doc.createElement("div");
        item.className = "flex items-center justify-between border-b border-border py-2 text-xs font-mono";
        item.textContent = (d.sourceLabel || "event") + " · " + (d.route || "pending") + (d.score != null ? " · " + Number(d.score).toFixed(2) : "");
        feedEl.prepend(item);
        while (feedEl.children.length > 8) feedEl.removeChild(feedEl.lastChild);
      } catch (_) {}
    });
    es.onerror = function () { if (statusEl) statusEl.textContent = "Reconnecting…"; };
    window.addEventListener("beforeunload", function () { es.close(); });
  }

  function initConfirmForms() {
    doc.addEventListener("submit", function (e) {
      var msg = e.target.getAttribute("data-confirm");
      if (msg && !window.confirm(msg)) e.preventDefault();
    });
  }

  doc.addEventListener("DOMContentLoaded", function () {
    initTheme(); initHtmxCsrf(); initCopyButtons(); initManageLinkBanner();
    initRuleCounter(); initDrawer(); initTabs(); initPlayground(); initSse(); initConfirmForms();
  });
})();
