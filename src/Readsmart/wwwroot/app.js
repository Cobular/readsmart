"use strict";
(() => {
  const $ = (selector, root = document) => root.querySelector(selector);
  const rows = () => [...document.querySelectorAll("#rows .row")];
  const current = () => $("#rows .row[aria-current]");

  function select(row, { open = true, scroll = true } = {}) {
    if (!row) return;
    current()?.removeAttribute("aria-current");
    row.setAttribute("aria-current", "true");
    if (scroll) row.scrollIntoView({ block: "nearest" });
    row.focus({ preventScroll: true });
    if (open) {
      document.body.classList.add("panel-open");
      catchBack();
      htmx.trigger(row, "open-panel");
    }
  }

  // On a phone the panel covers the list, so Android's back should close it and not the app.
  let back = null;
  function catchBack() {
    if (back || !("CloseWatcher" in window) || !matchMedia("(max-width: 1180px)").matches) return;
    back = new CloseWatcher();
    back.onclose = () => { back = null; closePanel(); };
  }

  function closePanel() {
    back?.destroy();
    back = null;
    document.body.classList.remove("panel-open");
    current()?.focus({ preventScroll: true });
  }

  function step(by) {
    const all = rows();
    const at = all.indexOf(current());
    select(all[at < 0 ? 0 : Math.min(all.length - 1, Math.max(0, at + by))]);
  }

  // Ready for the next search. The filters stay, and the list follows as it does for typing.
  function clearSearch() {
    const search = $("#q");
    search.value = "";
    search.focus();
    search.dispatchEvent(new Event("input", { bubbles: true }));
  }

  const visit = (url) => url && window.open(url, "_blank", "noopener,noreferrer");

  // Kept while the panel shows the document, so sharing it and then downloading it asks once.
  const markdown = new WeakMap();
  function getMarkdown(article) {
    if (!markdown.has(article)) {
      const text = fetchMarkdown(article.dataset.markdown);
      markdown.set(article, text);
      text.catch(() => markdown.delete(article));
    }
    return markdown.get(article);
  }

  /** Every error's message is one to show. */
  async function fetchMarkdown(url) {
    // The header is htmx's, so a session that ran out gets an answer and not a redirect.
    const response = await fetch(url, { headers: { "HX-Request": "true" } }).catch(() => null);
    if (response?.ok) return response.text();
    if (response?.status === 401) location.reload();
    const explained = response?.headers.get("Content-Type")?.startsWith("text/plain");
    throw new Error(explained ? await response.text() : "Couldn't get the document. Check your connection, then try again.");
  }

  // Takes a promise, because Safari only lets the click itself start a copy, not what comes later.
  async function copy(text) {
    const blob = text.then((value) => new Blob([value], { type: "text/plain" }));
    await navigator.clipboard.write([new ClipboardItem({ "text/plain": blob })]);
  }

  // A phone's share sheet goes straight to a person or an app. With a mouse, pasting is quicker.
  async function share(button, say) {
    const { title, url } = button.dataset;
    const text = url ? Promise.resolve(url) : getMarkdown(button.closest("article"));
    const sheet = navigator.share && matchMedia("(pointer: coarse)").matches;
    let copied = sheet ? null : copy(text);
    copied?.catch(() => {});

    const value = await text;
    if (sheet) {
      // The sheet has to open soon after a tap. If fetching took too long, the next tap won't wait.
      if (navigator.userActivation?.isActive === false) return say("Ready. Tap again to share.");
      say("");
      try {
        return await navigator.share(url ? { title, url } : { title, text: value });
      } catch (error) {
        // Closing the sheet is a choice. Anything else means it never opened, so copy instead.
        if (error.name === "AbortError") return;
        copied = copy(text);
      }
    }
    await copied.catch(() => { throw new Error("Couldn't copy. Try again."); });
    say(url ? "Copied the original link." : "Copied as Markdown.");
  }

  async function download(button, say) {
    const text = await getMarkdown(button.closest("article"));
    const link = document.createElement("a");
    link.href = URL.createObjectURL(new Blob([text], { type: "text/markdown" }));
    link.download = button.dataset.download;
    link.click();
    // Not straight away: some browsers read it only after asking where to save.
    setTimeout(() => URL.revokeObjectURL(link.href), 60_000);
    say("Downloaded.");
  }

  async function run(action, button) {
    const said = $(".shared", button.closest("article"));
    const say = (words) => { said.textContent = words; };
    say(button.dataset.url ? "" : "Getting the document…");
    try { await action(button, say); } catch (error) { say(error.message); }
  }

  document.addEventListener("click", (event) => {
    if (event.target.closest("[data-close]")) return closePanel();
    const button = event.target.closest("[data-share], [data-download]");
    if (button) return run("download" in button.dataset ? download : share, button);
    if (event.target.closest(".clear")) return clearSearch();
    const row = event.target.closest("#rows .row");
    if (row && !event.target.closest("a") && !String(getSelection())) select(row, { scroll: false });
  });

  document.addEventListener("keydown", (event) => {
    if (event.metaKey || event.ctrlKey || event.altKey || event.isComposing) return;
    const search = $("#q");
    if (!search) return;

    if (event.target === search) {
      // Escape empties the box first, then leaves it. Down goes straight from typing into the results.
      if (event.key === "Escape" && search.value !== "") {
        event.preventDefault();
        clearSearch();
      } else if (event.key === "Escape" || event.key === "ArrowDown") {
        event.preventDefault();
        search.blur();
        if (event.key === "ArrowDown") step(0);
      }
      // The box starts out focused, so the shortcut for reaching it shouldn't type a slash.
      if (event.key === "/" && search.value === "") event.preventDefault();
      return;
    }

    if (event.target.closest("input, textarea, select, [contenteditable]")) return;
    const onControl = event.target.closest("a, button");
    switch (event.key) {
      case "/": search.focus(); search.select(); break;
      case "j": case "ArrowDown": step(1); break;
      case "k": case "ArrowUp": step(-1); break;
      case "Enter": if (onControl) return; visit(current()?.dataset.reader); break;
      case "o": visit(current()?.dataset.original || current()?.dataset.reader); break;
      case "Escape": closePanel(); break;
      default: return;
    }
    event.preventDefault();
  });

  // The filters were drawn for the first search. Point them at the current one.
  document.addEventListener("htmx:afterSettle", (event) => {
    if (event.target.id !== "results") return;
    const query = $("#q").value.trim();
    for (const link of document.querySelectorAll(".rail li a")) {
      const url = new URL(link.href);
      if (query) url.searchParams.set("q", query); else url.searchParams.delete("q");
      link.href = url;
    }
  });

  // Typing sends searches all the time, so only a slow one says anything, and then for how long.
  const searching = $("#searching");
  if (searching) {
    const isSearch = (event) => event.detail.target?.id === "results";
    let timer = null;
    const stop = () => {
      clearInterval(timer);
      timer = null;
      searching.textContent = "";
      delete searching.dataset.seconds;
      document.body.classList.remove("searching");
    };
    document.addEventListener("htmx:beforeRequest", (event) => {
      if (!isSearch(event)) return;
      stop();
      const started = performance.now();
      timer = setInterval(() => {
        const seconds = Math.floor((performance.now() - started) / 1000);
        if (!searching.textContent) searching.textContent = "Searching…";
        // Drawn by the stylesheet, so a screen reader says "Searching" once and not every second.
        if (seconds >= 2) searching.dataset.seconds = seconds;
        document.body.classList.add("searching");
      }, 300);
      const mine = timer;
      // A newer search replaces this one, and has its own timer by the time this ends.
      event.detail.xhr.addEventListener("loadend", () => { if (timer === mine) stop(); });
    });
  }

  // Without this, a search with no signal leaves the last one's results looking current.
  const unreachable = $("#unreachable");
  if (unreachable) {
    document.addEventListener("htmx:sendError", () => { unreachable.hidden = false; });
    document.addEventListener("htmx:afterOnLoad", () => { unreachable.hidden = true; });
  }

  // A thumbnail that won't load leaves the initial behind it. Errors don't bubble, so capture.
  document.addEventListener("error", (event) => {
    if (event.target instanceof HTMLImageElement && event.target.closest(".thumb")) event.target.remove();
  }, true);

  document.addEventListener("submit", (event) => {
    const form = event.target;
    if (form.dataset.confirm && !confirm(form.dataset.confirm)) return event.preventDefault();
    if (form.method === "post") {
      // After the browser has read the form, so the button's own value still goes along.
      setTimeout(() => form.querySelectorAll("button").forEach((b) => { b.disabled = true; }));
    }
  });
  addEventListener("pageshow", () => document.querySelectorAll("button:disabled").forEach((b) => { b.disabled = false; }));

  // Only for the offline page. Everything else works without it.
  navigator.serviceWorker?.register("/sw.js").catch(() => {});
})();
