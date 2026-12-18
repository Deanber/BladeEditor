using System.Net;
using System.Text;
using BladeEngine.App;

namespace BladeEditor.Projects;

/// <summary>Builds a Page entry with optional script bindings and package navigation.</summary>
internal static class WebPlayerPage
{
    internal static void Write(AppPage page, string path, string navigation, WebPlayback playback)
    {
        // Reserve the route selector's row on short screens, including landscape phones.
        string routeStyle = navigation.Length == 0 ? "" :
            "body { padding-top: 60px; } main { max-height: calc(100vh - 60px); max-height: calc(100dvh - 60px); }";
        var elements = new StringBuilder();
        foreach (var element in page.Elements)
        {
            string text = WebUtility.HtmlEncode(element.Text);
            string style = "";
            if (element.Transform is { } t && t != AppTransform2D.Identity)
            {
                // CSS applies scale, rotation and translation about the arranged box, like Transform2D.Resolve.
                style = FormattableString.Invariant(
                    $" style=\"transform-origin:{t.OriginX * 100}% {t.OriginY * 100}%;transform:translate({t.X}px,{t.Y}px) rotate({t.RotationDegrees % 360}deg) scale({t.ScaleX},{t.ScaleY})\"");
            }

            elements.AppendLine(element.Kind switch
            {
                AppPageElementKind.Label => $"  <div{style}>{text}</div>",
                AppPageElementKind.Button => $"  <button type=\"button\" data-action=\"{WebUtility.HtmlEncode(element.Action)}\"{style}>{text}</button>",
                _ => throw new InvalidDataException($"Unsupported Page element: {element.Kind}.")
            });
        }

        // Keep the layout and input states in sync with AppRuntime/PageWindow.cpp and AppGraph/UI/Controls.
        File.WriteAllText(path, $$"""
            <!doctype html>
            <html>
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            {{playback.Head(page.Title)}}
            <style>
              * { box-sizing: border-box; }
              [hidden] { display: none; }
              body {
                margin: 0; min-height: 100vh; min-height: 100dvh; display: flex;
                background: #0e1014; color: #f0f5ff; color-scheme: dark;
                font: 16px "Segoe UI", system-ui, sans-serif;
              }
              main, section {
                margin: auto; display: flex; flex-direction: column; gap: 8px;
                background: #14171c; padding: 16px; width: min(100%, {{page.Width}}px);
              }
              main { height: {{page.Height}}px; max-height: 100dvh; overflow: auto; }{{routeStyle}}
              main > *, button {
                flex: none; min-width: 0; white-space: pre; overflow: hidden;
                text-overflow: ellipsis; text-align: left;
              }
              main > div { height: 28px; line-height: 28px; }
              button {
                appearance: none; height: 34px; padding: 0 10px; border: 0; border-radius: 0;
                color: inherit; font: inherit; background: #24384a; cursor: pointer;
              }
              button:hover { background: #3d524a; }
              button:active { background: #172430; }
              button:focus-visible { outline: 1px solid #66d9e6; outline-offset: -1px; }
            </style>
            </head>
            <body>
            {{playback.StartupLogo()}}
            <main>
            {{elements}}</main>
            <section id="closed" hidden lang="en">
              Page closed
              <button type="button">Reopen</button>
            </section>
            <script>
            (() => {
              const page = document.querySelector("main");
              const closed = document.getElementById("closed");
              const reopen = closed.querySelector("button");
              let previous;
              Array.from(page.children).forEach((button, index) => {
                if (!button.matches("button")) return;
                button.addEventListener("click", () => {
                  const action = button.dataset.action;
                  const event = new CustomEvent("blade-action", {
                    bubbles: true, cancelable: true, detail: { action, index }
                  });
                  if (!button.dispatchEvent(event) || action !== "close") return;
                  // A regular browser tab may refuse window.close(). Keep it usable offline.
                  if (window.opener) window.close();
                  previous = button;
                  page.hidden = true;
                  closed.hidden = false;
                  reopen.focus();
                });
              });
              reopen.addEventListener("click", () => {
                closed.hidden = true;
                page.hidden = false;
                previous.focus();
              });
            })();
            </script>
            {{playback.Page(page)}}{{navigation}}
            </body>
            </html>
            """);
    }
}
