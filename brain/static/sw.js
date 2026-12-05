// Lets Jarvis be installed as an app; always uses the network (answers must be live).
self.addEventListener("install", e => self.skipWaiting());
self.addEventListener("activate", e => self.clients.claim());
self.addEventListener("fetch", () => {});
