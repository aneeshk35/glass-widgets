// Runs inside ChatGPT, Claude, Gemini and Grok tabs.
// Reports two things only: is a reply being written right now, and is a usage-limit notice showing.
// No chat text ever leaves the page (the only text sent is a short reset time like "4:00 PM").
(() => {
  const host = location.hostname;
  const onX = host === "x.com" || host.endsWith(".x.com") || host === "twitter.com" || host.endsWith(".twitter.com");
  const site =
    host.includes("claude") ? "claude" :
    host.includes("gemini") ? "gemini" :
    host.includes("grok") || onX ? "grok" :
    "chatgpt";
  // X is a single-page app: the script is injected on /i/grok but the tab can move on to the
  // timeline without reloading, so it only reports while it's still on Grok.
  const active = () => !onX || location.pathname.startsWith("/i/grok");

  // Each site shows a "stop" control only while it is generating.
  const STOP_SELECTORS = {
    chatgpt: ['button[data-testid="stop-button"]', 'button[aria-label*="stop" i]'],
    claude: ['[data-is-streaming="true"]', 'button[aria-label*="stop" i]'],
    gemini: ['button[aria-label*="stop" i]', 'mat-icon[fonticon="stop"]', ".stop-icon"],
    grok: ['button[aria-label*="stop" i]'],
  };
  const NOT_GENERATION = /shar|record|voice|dictat|listen|read aloud|speak/i;

  const isVisible = (el) => !!el && el.getClientRects().length > 0;

  function isGenerating() {
    for (const selector of STOP_SELECTORS[site]) {
      for (const el of document.querySelectorAll(selector)) {
        const label = el.getAttribute("aria-label") || "";
        if (NOT_GENERATION.test(label)) continue;
        if (isVisible(el)) return true;
      }
    }
    return false;
  }

  const LIMIT =
    /(usage limit|message limit|rate limit|limit reached|reached (?:your|the) (?:\w+ )?limit|hit (?:your|the) (?:\w+ )?limit|out of (?:free )?messages)/i;

  // Only a reset that looks like a time or a wait ("5 PM", "17:30", "tomorrow at 9 AM",
  // "2 hours 13 min") is ever taken, so no other text after "until" can be sent.
  const TIME = String.raw`\d{1,2}(?::\d{2})?\s*[ap](?:\.m\.|m)|\d{1,2}:\d{2}`;
  const RESET = new RegExp(
    String.raw`(?:until|resets?(?: at| in| on)?|try again (?:at|in|after)|available again (?:at|in))\s+(` +
      String.raw`(?:tomorrow|today)(?:\s+at)?(?:\s+(?:${TIME}))?` +
      String.raw`|(?:${TIME})(?:\s+(?:tomorrow|today))?` +
      String.raw`|\d{1,3}\s*(?:seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|[hms])\b(?:,?\s*(?:and\s+)?\d{1,2}\s*(?:minutes?|mins?|[ms])\b)?` +
      String.raw`)(\s*\([A-Za-z_/+-]{1,24}\))?`,
    "i"
  );

  // Text of a region, leaving out what the person is typing and the messages themselves.
  const SKIP = '[contenteditable]:not([contenteditable="false"]), textarea, input, [data-message-author-role], [data-testid^="conversation-turn"], article';
  function regionText(el) {
    let text = "";
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT, {
      acceptNode: (node) => {
        const parent = node.parentElement;
        if (!parent || parent.closest(SKIP) || parent.getClientRects().length === 0) return NodeFilter.FILTER_REJECT;
        return NodeFilter.FILTER_ACCEPT;
      },
    });
    for (let node = walker.nextNode(); node && text.length < 600; node = walker.nextNode()) text += node.nodeValue + " ";
    return text.slice(0, 600);
  }

  // Limit notices appear as alerts or banners near the message box, so only small regions are scanned.
  function limitState() {
    const regions = document.querySelectorAll(
      '[role="alert"], [role="status"], [data-testid*="limit" i], [class*="limit" i], [class*="banner" i], form, footer'
    );
    for (const el of regions) {
      if (!isVisible(el) || el.closest(SKIP)) continue;
      const text = regionText(el);
      if (!LIMIT.test(text)) continue;
      const m = text.match(RESET);
      return { limited: true, resetText: m ? (m[1] + (m[2] || "")).trim().slice(0, 40) : null };
    }
    return { limited: false, resetText: null };
  }

  let lastKey = "";
  let lastSent = 0;
  let limit = { limited: false, resetText: null };
  let lastLimitCheck = 0;

  function tick() {
    if (!active()) return; // the app drops a tab that stops reporting
    const now = Date.now();
    if (now - lastLimitCheck > 5000) {
      limit = limitState();
      lastLimitCheck = now;
    }
    const state = { site, generating: isGenerating(), ...limit };
    const key = JSON.stringify(state);
    // Send on every change, plus a heartbeat so the app knows the tab is still open.
    if (key !== lastKey || now - lastSent > 4000) {
      lastKey = key;
      lastSent = now;
      try {
        chrome.runtime.sendMessage({ type: "ai-tab", state });
      } catch {
        clearInterval(timer); // extension was reloaded or removed
      }
    }
  }

  const timer = setInterval(tick, 1500);
  tick();
})();
