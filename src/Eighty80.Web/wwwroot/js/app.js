(function () {
  "use strict";

  var html = document.documentElement;
  var THEME_KEY = "eighty80_theme";

  function applyTheme(mode) {
    if (mode === "dark") {
      html.classList.add("dark");
    } else if (mode === "light") {
      html.classList.remove("dark");
    } else if (window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches) {
      html.classList.add("dark");
    } else {
      html.classList.remove("dark");
    }
  }

  function initTheme() {
    var saved = null;
    try {
      saved = localStorage.getItem(THEME_KEY);
    } catch (_) {}
    applyTheme(saved);

    document.addEventListener("click", function (e) {
      var btn = e.target.closest("[data-theme-toggle]");
      if (!btn) return;
      var next = html.classList.contains("dark") ? "light" : "dark";
      applyTheme(next);
      try {
        localStorage.setItem(THEME_KEY, next);
      } catch (_) {}
    });
  }

  function initHtmxCsrf() {
    document.body.addEventListener("htmx:configRequest", function (evt) {
      var meta = document.querySelector('meta[name="csrf-token"]');
      if (meta && meta.content) {
        evt.detail.headers["RequestVerificationToken"] = meta.content;
      }
    });
  }

  function initCopyButtons() {
    document.addEventListener("click", function (e) {
      var btn = e.target.closest("[data-copy-target],[data-copy-text]");
      if (!btn) return;

      var text = btn.getAttribute("data-copy-text");
      if (!text) {
        var sel = btn.getAttribute("data-copy-target");
        var target = sel ? document.querySelector(sel) : null;
        if (!target) return;
        text = target.value !== undefined ? target.value : target.textContent;
      }

      if (!text || !navigator.clipboard) return;
      navigator.clipboard.writeText(text.trim()).then(function () {
        var orig = btn.textContent;
        btn.textContent = "Copied";
        window.setTimeout(function () {
          btn.textContent = orig;
        }, 1200);
      }).catch(function () {});
    });
  }

  function initManageLinkBanner() {
    var banner = document.querySelector("[data-manage-link-banner]");
    if (!banner) return;

    var endpointId = banner.getAttribute("data-endpoint-id");
    if (!endpointId) return;

    var storageKey = "eighty80_once_manage_" + endpointId;
    var url = null;
    try {
      url = sessionStorage.getItem(storageKey);
    } catch (_) {}

    if (!url) return;

    banner.classList.remove("hidden");
    var input = banner.querySelector("[data-manage-link-input]");
    if (input) input.value = url;

    var copyBtn = banner.querySelector("[data-manage-link-copy]");
    if (copyBtn) copyBtn.setAttribute("data-copy-text", url);

    var downloadBtn = banner.querySelector("[data-manage-link-download]");
    if (downloadBtn) {
      downloadBtn.addEventListener("click", function () {
        var content = "8080.sh One-Time Manage Link\n" +
          "Endpoint ID: " + endpointId + "\n" +
          "Manage URL: " + url + "\n\n" +
          "Keep this safe. Only the SHA-256 hash is stored on the server.\n";
        var blob = new Blob([content], { type: "text/plain;charset=utf-8" });
        var a = document.createElement("a");
        a.href = URL.createObjectURL(blob);
        a.download = "8080sh-manage-link-" + endpointId.slice(0, 8) + ".txt";
        document.body.appendChild(a);
        a.click();
        a.remove();
        window.setTimeout(function () { URL.revokeObjectURL(a.href); }, 2000);
      });
    }

    var dismissBtn = banner.querySelector("[data-manage-link-dismiss]");
    if (dismissBtn) {
      dismissBtn.addEventListener("click", function () {
        banner.classList.add("hidden");
        try { sessionStorage.removeItem(storageKey); } catch (_) {}
      });
    }
  }

  function initRuleCounter() {
    var vagueWords = ["important", "urgent", "errors", "error", "problems", "problem", "issues", "anything", "bad", "stuff"];

    function updateCounter(input) {
      var id = input.getAttribute("data-rule-counter");
      var counter = id ? document.querySelector('[data-rule-count-for="' + id + '"]') : null;
      var warn = id ? document.querySelector('[data-rule-warn-for="' + id + '"]') : null;
      var val = input.value || "";
      if (counter) counter.textContent = val.length + " / 200";
      if (!warn) return;
      var trimmed = val.trim().toLowerCase();
      var isVague = trimmed.length > 0 && (trimmed.length < 12 || vagueWords.indexOf(trimmed) >= 0);
      if (isVague) {
        warn.textContent = "Rule looks vague. Name a field, threshold, or event condition (e.g. amount_due >= 5000).";
        warn.classList.remove("hidden");
      } else {
        warn.textContent = "";
        warn.classList.add("hidden");
      }
    }

    document.querySelectorAll("[data-rule-counter]").forEach(updateCounter);
    document.addEventListener("input", function (e) {
      if (e.target && e.target.matches("[data-rule-counter]")) {
        updateCounter(e.target);
      }
    });
  }

  function initDrawer() {
    var drawer = document.getElementById("event-drawer");
    var backdrop = document.getElementById("event-drawer-backdrop");
    var body = document.getElementById("event-drawer-body");
    if (!drawer || !backdrop || !body) return;

    var lastTrigger = null;

    function openDrawer() {
      drawer.classList.remove("hidden");
      backdrop.classList.remove("hidden");
      drawer.setAttribute("aria-hidden", "false");
      var closeBtn = drawer.querySelector("[data-drawer-close]");
      if (closeBtn) closeBtn.focus();
    }

    function closeDrawer() {
      drawer.classList.add("hidden");
      backdrop.classList.add("hidden");
      drawer.setAttribute("aria-hidden", "true");
      if (lastTrigger && typeof lastTrigger.focus === "function") {
        lastTrigger.focus();
        lastTrigger = null;
      }
    }

    document.addEventListener("click", function (e) {
      var trigger = e.target.closest("[data-drawer-trigger]");
      if (trigger) {
        lastTrigger = trigger;
      }
      if (e.target.closest("[data-drawer-close]") || e.target === backdrop) {
        closeDrawer();
      }
    });

    document.addEventListener("keydown", function (e) {
      if (e.key === "Escape" && !drawer.classList.contains("hidden")) {
        closeDrawer();
      }
    });

    document.body.addEventListener("htmx:afterSwap", function (evt) {
      if (evt.detail && evt.detail.target === body) {
        openDrawer();
      }
    });
  }

  function initTabs() {
    document.addEventListener("click", function (e) {
      var tab = e.target.closest("[data-tab-target]");
      if (!tab) return;
      var group = tab.getAttribute("data-tab-group");
      var targetId = tab.getAttribute("data-tab-target");
      if (!group || !targetId) return;

      document.querySelectorAll('[data-tab-group="' + group + '"]').forEach(function (t) {
        var active = t === tab;
        t.setAttribute("aria-selected", active ? "true" : "false");
        t.classList.toggle("border-accent", active);
        t.classList.toggle("text-text", active);
        t.classList.toggle("text-text-2", !active);
        t.classList.toggle("border-transparent", !active);
      });

      document.querySelectorAll('[data-tab-panel="' + group + '"]').forEach(function (p) {
        p.classList.toggle("hidden", p.id !== targetId);
      });
    });
  }

  function initPlayground() {
    var root = document.querySelector("[data-playground]");
    if (!root) return;

    var payloadInput = root.querySelector("#pg-payload");
    var ruleInput = root.querySelector("#pg-rule");
    var presetInput = root.querySelector("#pg-preset");
    var resultBox = root.querySelector("#pg-result");
    var createPreset = root.querySelector("#pg-create-preset");
    var createRule = root.querySelector("#pg-create-rule");

    root.addEventListener("click", function (e) {
      var btn = e.target.closest("[data-preset-btn]");
      if (!btn) return;
      var key = btn.getAttribute("data-preset-key");
      var tpl = document.getElementById("tpl-preset-" + key);
      if (!tpl) return;
      if (presetInput) presetInput.value = key;
      if (payloadInput) payloadInput.value = tpl.textContent.trim();
      var defaultRule = btn.getAttribute("data-preset-rule") || "";
      if (ruleInput) {
        ruleInput.value = defaultRule;
        ruleInput.dispatchEvent(new Event("input", { bubbles: true }));
      }
      root.querySelectorAll("[data-preset-btn]").forEach(function (b) {
        var active = b === btn;
        b.classList.toggle("border-accent", active);
        b.classList.toggle("bg-surface-2", active);
      });
    });

    var form = root.querySelector("#pg-form");
    if (form) {
      form.addEventListener("submit", function (e) {
        e.preventDefault();
        if (!resultBox) return;

        var turnstileEl = form.querySelector('[name="cf-turnstile-response"]');
        var body = {
          preset: presetInput ? presetInput.value : "stripe",
          ruleText: ruleInput ? ruleInput.value : "",
          payloadJson: payloadInput ? payloadInput.value : "{}",
          turnstileToken: turnstileEl ? turnstileEl.value : ""
        };

        if (createPreset) createPreset.value = body.preset;
        if (createRule) createRule.value = body.ruleText;

        resultBox.textContent = "Scoring...";
        fetch("/api/v1/playground/run", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(body)
        })
          .then(function (r) { return r.json().then(function (d) { return { ok: r.ok, status: r.status, data: d }; }); })
          .then(function (res) {
            if (!res.ok) {
              resultBox.textContent = res.data.error || ("Error " + res.status);
              return;
            }
            var d = res.data;
            var lines = [
              "Score: " + (d.score !== null && d.score !== undefined ? Number(d.score).toFixed(2) : "—") + " · Route: " + d.route,
              "Latency: " + d.latencyMs + " ms · Provider: " + d.provider
            ];
            if (d.vagueWarning) lines.push("Note: " + d.vagueWarning);
            if (d.cleanedPayload) lines.push("", "Scrubbed payload:", d.cleanedPayload);
            resultBox.textContent = lines.join("\n");
          })
          .catch(function () {
            resultBox.textContent = "Network error while scoring payload.";
          });
      });
    }

    var createForm = root.querySelector("#pg-create-form");
    if (createForm) {
      createForm.addEventListener("submit", function () {
        if (createPreset && presetInput) createPreset.value = presetInput.value;
        if (createRule && ruleInput) createRule.value = ruleInput.value;
      });
    }
  }

  function initSse() {
    var el = document.querySelector("[data-sse-url]");
    if (!el || typeof EventSource === "undefined") return;

    var url = el.getAttribute("data-sse-url");
    if (!url) return;

    var statusEl = document.querySelector("[data-sse-status]");
    var feedEl = document.querySelector("[data-sse-events]");
    var es = new EventSource(url);

    es.addEventListener("ping", function () {
      if (statusEl) statusEl.textContent = "Connected · waiting for events";
    });

    es.addEventListener("event", function (evt) {
      if (statusEl) statusEl.textContent = "Live event received";
      if (!feedEl) return;
      try {
        var data = JSON.parse(evt.data);
        var item = document.createElement("div");
        item.className = "flex items-center justify-between border-b border-border py-2 text-xs font-mono";
        var label = (data.sourceLabel || "event") + " · " + (data.route || "pending");
        if (data.score !== null && data.score !== undefined) {
          label += " · " + Number(data.score).toFixed(2);
        }
        item.textContent = label;
        feedEl.prepend(item);
        while (feedEl.children.length > 8) {
          feedEl.removeChild(feedEl.lastChild);
        }
      } catch (_) {}
    });

    es.onerror = function () {
      if (statusEl) statusEl.textContent = "Reconnecting…";
    };

    window.addEventListener("beforeunload", function () {
      es.close();
    });
  }

  function initConfirmForms() {
    document.addEventListener("submit", function (e) {
      var msg = e.target.getAttribute("data-confirm");
      if (msg && !window.confirm(msg)) {
        e.preventDefault();
      }
    });
  }

  document.addEventListener("DOMContentLoaded", function () {
    initTheme();
    initHtmxCsrf();
    initCopyButtons();
    initManageLinkBanner();
    initRuleCounter();
    initDrawer();
    initTabs();
    initPlayground();
    initSse();
    initConfirmForms();
  });
})();
