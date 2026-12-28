"use strict";
// Shows a page of our own when there's no connection, since an installed app has no browser
// around it to do that. Nothing anyone saved or searched for is ever kept on the phone.
const CACHE = "offline-1";
const FILES = ["/offline.html", "/app.css", "/favicon.svg"];

self.addEventListener("install", (event) => {
  event.waitUntil(caches.open(CACHE).then((cache) => cache.addAll(FILES.map((file) => new Request(file, { cache: "reload" })))));
});

self.addEventListener("activate", (event) => {
  event.waitUntil(caches.keys().then((names) => Promise.all(names.filter((name) => name !== CACHE).map((name) => caches.delete(name)))));
});

self.addEventListener("fetch", (event) => {
  const { request } = event;
  const { origin, pathname } = new URL(request.url);
  const file = request.mode === "navigate" ? FILES[0] : origin === location.origin && FILES.includes(pathname) ? pathname : null;
  if (file) event.respondWith(fetch(request).catch(() => caches.match(file)));
});
