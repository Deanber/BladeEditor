(() => {
  "use strict";
  const routes = JSON.parse(document.getElementById("blade-routes").textContent);
  const select = document.createElement("select");
  select.setAttribute("aria-label", "Scenes and Pages");
  select.style.cssText = "position:fixed;z-index:10;top:12px;left:12px;width:auto;max-width:calc(100vw - 24px);" +
    "background:#141b26ed;color:#fff;font:14px system-ui;padding:8px 12px;border:1px solid #ffffff38;border-radius:8px";
  const current = location.pathname.split("/").pop() || "index.html";
  for (const route of routes) {
    select.add(new Option(route.path, route.file, false, route.file === current));
  }
  select.addEventListener("change", () => location.assign(select.value));
  document.body.append(select);
  // Only resolve authored actions against the files actually included in this build.
  document.addEventListener("blade-action", event => {
    if (event.defaultPrevented || !event.detail.action.startsWith("open:")) return;
    const target = event.detail.action.slice(5);
    const route = routes.find(r => r.id === target || r.path === target || "Assets/" + r.path === target);
    if (route) location.assign(route.file);
  });
})();
