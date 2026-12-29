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

  // A phone's share sheet goes straight to a person or an app. With a mouse, pasting is quicker.
  async function share(button) {
    const { title, url, text } = button.dataset;
    const said = $(".shared", button.closest("article"));
    said.textContent = "";
    if (navigator.share && matchMedia("(pointer: coarse)").matches) {
      try {
        return await navigator.share(url ? { title, url } : { title, text });
      } catch (error) {
        // Closing the sheet is a choice. Anything else means it never opened, so copy instead.
        if (error.name === "AbortError") return;
      }
    }
    try {
      await navigator.clipboard.writeText(url ?? text);
      said.textContent = url ? "Copied the original link." : "Copied with your highlights and notes.";
    } catch {
      said.textContent = "Couldn't copy. Try again.";
    }
  }

  document.addEventListener("click", (event) => {
    if (event.target.closest("[data-close]")) return closePanel();
    const sharing = event.target.closest("[data-share]");
    if (sharing) return share(sharing);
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
