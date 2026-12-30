const appRoot = document.querySelector("#app");
const money = cents => new Intl.NumberFormat("en-US", { style: "currency", currency: "USD", maximumFractionDigits: 0 }).format(cents / 100);
const formatCurrency = (minor, code) => new Intl.NumberFormat(undefined, { style: "currency", currency: code, minimumFractionDigits: 0, maximumFractionDigits: 2 }).format(minor / 100);
const DONATION_PRESETS = { USD: [25, 50, 100, 250], NGN: [10000, 25000, 50000, 100000], GBP: [20, 40, 80, 200], EUR: [20, 50, 100, 200] };
const PAYMENT_ACTIVITY_LIMIT = 500;
const esc = value => String(value ?? "").replace(/[&<>"']/g, char => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[char]);
let csrfToken = "";
let campaigns = [];

async function request(url, options = {}) {
  const headers = new Headers(options.headers || {});
  if (options.method && options.method !== "GET" && csrfToken) headers.set("X-CSRF-TOKEN", csrfToken);
  if (options.body && !(options.body instanceof FormData)) headers.set("Content-Type", "application/json");
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 60000);
  let response;
  try {
    response = await fetch(url, { ...options, headers, signal: controller.signal });
  } catch (issue) {
    if (controller.signal.aborted) throw new Error("The server took too long to respond. Please try again.");
    throw new Error("Could not connect to the server. Please check your connection and try again.", { cause: issue });
  } finally {
    clearTimeout(timeout);
  }
  const payload = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(payload.error || payload.detail || `Request failed (${response.status})`);
  return payload;
}

async function loadCsrf() {
  try { csrfToken = (await request("/api/csrf")).token || ""; } catch { csrfToken = ""; }
}

function brand() {
  return `<a class="brand" href="/" aria-label="Kindwell home"><span class="brand-mark" aria-hidden="true">k</span><span>kindwell</span></a>`;
}

function header() {
  return `<header class="site-header"><div class="header-inner">${brand()}<nav class="main-nav" id="main-nav" aria-label="Main navigation"><a href="/#home">Home</a><a href="/fundraisers">View ongoing fundraisers</a><a href="/people">People</a><a href="/community">Community</a><a href="/#how-it-works">How it works</a><a href="/#about">About us</a><a href="/contact">Contact</a></nav><div class="header-actions"><a class="live-demo-link" href="/payment-demo"><span class="live-demo-dot" aria-hidden="true"></span>Live Payment </a><a class="login-link" href="/login">Log in</a><a class="button button-small" href="/#fundraisers">Find a cause</a><button class="mobile-menu" aria-label="Toggle navigation" aria-expanded="false" aria-controls="main-nav"><svg width="19" height="19" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M4 7h16M4 12h16M4 17h16"/></svg></button></div></div></header>`;
}

function footer() {
  return `<footer class="site-footer" id="contact"><div class="footer-inner"><div class="footer-top"><div class="footer-brand">${brand()}<p>Small acts of care can make a lasting difference. Good things grow together.</p></div><div class="footer-links"><a href="/#fundraisers">Browse fundraisers</a><a href="/people">People</a><a href="/community">Community</a><a href="/#how-it-works">How it works</a><a href="/contact">Contact</a><a href="/privacy">Privacy</a><a href="/terms">Terms</a><a href="https://instagram.com" target="_blank" rel="noreferrer">Instagram</a><a href="https://facebook.com" target="_blank" rel="noreferrer">Facebook</a></div></div><div class="footer-bottom"><span>© 2016 Kindwell. Made with care.</span><span>Questions? <a href="mailto:hello@kindwell.care">hello@kindwell.care</a></span></div></div></footer>`;
}

function progress(campaign) { return Math.min(100, Math.round(campaign.raised / campaign.goal * 100)); }

function simulatedBalance(item, now) {
  const { startingAmount, goal } = item;
  if (goal <= 0 || startingAmount >= goal) return startingAmount;
  const increment = goal > 1000000 ? 500 : 200;
  const stepsToGoal = Math.ceil((goal - startingAmount) / increment);
  const elapsedSteps = Math.max(0, Math.floor((now - Date.parse(item.startedAt)) / (5 * 60 * 60 * 1000)));
  const step = elapsedSteps % (stepsToGoal + 1);
  return Math.min(goal, startingAmount + step * increment);
}

function demoElapsedTime(milliseconds) {
  const seconds = Math.max(0, Math.floor(milliseconds / 1000));
  if (seconds < 60) return `${seconds}s ago`;
  if (seconds < 3600) return `${Math.floor(seconds / 60)}m ago`;
  return `${Math.floor(seconds / 3600)}h ago`;
}

function createDemoExampleGenerator(random = Math.random) {
  const firstNames = ["Alex", "Jordan", "Taylor", "Sam", "Morgan", "Casey", "Avery", "Riley", "Jamie", "Cameron", "Olivia", "Emma", "Noah", "Liam", "Maya", "Ethan", "Grace", "Mason", "Chloe", "Lucas", "Sophia", "Elijah", "Amelia", "Benjamin", "Zoe", "Daniel", "Nora", "Isaac", "Lily", "Caleb"];
  const lastNames = ["Johnson", "Miller", "Davis", "Wilson", "Brown", "Parker", "Walker", "Carter", "Brooks", "Reed", "Adams", "Bennett", "Coleman", "Cooper", "Diaz", "Foster", "Garcia", "Harris", "Jackson", "Lewis", "Martin", "Mitchell", "Nguyen", "Robinson", "Scott", "Taylor", "Thomas", "Turner", "White", "Young"];
  const names = firstNames.flatMap(first => lastNames.map(last => `${first} ${last}`));
  const recentNames = [];
  let previousAmount = 0;
  return () => {
    const available = names.filter(name => !recentNames.includes(name));
    const name = available[Math.floor(random() * available.length)];
    recentNames.push(name);
    if (recentNames.length > 100) recentNames.shift();
    let amount = 5 + Math.floor(random() * 9996);
    if (amount === previousAmount) amount = amount === 10000 ? 5 : amount + 1;
    previousAmount = amount;
    return { name, amount };
  };
}

async function renderPaymentDemo() {
  document.title = "Payment activity simulation | Kindwell";
  appRoot.innerHTML = `${header()}<main class="page-wrap page-shell payment-demo"><span class="demo-label"><span class="live-demo-dot" aria-hidden="true"></span>Live payment <span>SIMULATION ONLY</span></span><h1>Payment activity</h1><section class="demo-panel" aria-label="Fictional payment activity"><div id="demo-feed" aria-live="polite"></div></section></main>${footer()}`;
  setupMenu();
  const feed = document.querySelector("#demo-feed");
  const nextExample = createDemoExampleGenerator();
  const addExample = (ageMilliseconds = 0) => {
    const { name, amount } = nextExample();
    const createdAt = performance.now() - ageMilliseconds;
    feed.insertAdjacentHTML("afterbegin", `<article class="demo-event" data-created-at="${createdAt}"><span><strong>${esc(name)}</strong> donated <strong>${money(amount * 100)}</strong><small></small><small>Donation confirmed</small></span><span class="demo-event-time" aria-live="off">${demoElapsedTime(ageMilliseconds)}</span></article>`);
    while (feed.children.length > PAYMENT_ACTIVITY_LIMIT) feed.lastElementChild.remove();
  };
  for (let i = PAYMENT_ACTIVITY_LIMIT - 1; i >= 0; i--) addExample(i * 12000);
  setInterval(addExample, 12000);
  setInterval(() => {
    const now = performance.now();
    feed.querySelectorAll(".demo-event").forEach(event => {
      event.querySelector(".demo-event-time").textContent = demoElapsedTime(now - Number(event.dataset.createdAt));
    });
  }, 1000);
}

function fundraiserUrl(campaign) {
  const url = new URL(`/fundraisers/${encodeURIComponent(campaign.slug)}`, "https://kindwell.care");
  const canonical = document.querySelector('link[rel="canonical"]');
  if (canonical) {
    const canonicalUrl = new URL(canonical.href);
    if (canonicalUrl.protocol === "https:" && canonicalUrl.hostname !== "onrender.com" && !canonicalUrl.hostname.endsWith(".onrender.com")
        && canonicalUrl.pathname === url.pathname) return canonicalUrl.href;
  }
  return url.href;
}

function socialShareUrls(campaign, url) {
  const facebook = new URL("https://www.facebook.com/sharer/sharer.php");
  facebook.searchParams.set("u", url);
  const whatsapp = new URL("https://api.whatsapp.com/send");
  whatsapp.searchParams.set("text", `${campaign.title}\n${url}`);
  return { facebook: facebook.href, whatsapp: whatsapp.href };
}

async function copyFundraiserLink(url, notice) {
  try {
    if (!navigator.clipboard?.writeText) throw new Error("Clipboard unavailable");
    await navigator.clipboard.writeText(url);
    notice.textContent = "Link copied.";
  } catch {
    notice.textContent = "Couldn't copy the link. Please select and copy it manually.";
  }
}

function openShareDialog(campaign, trigger) {
  const root = document.querySelector("#modal-root");
  const url = fundraiserUrl(campaign);
  const pct = progress(campaign);
  const story = (campaign.story || "").trim() || (campaign.summary || "").trim();
  const storyExcerpt = story.length > 220 ? `${story.slice(0, story.lastIndexOf(" ", 220) > 120 ? story.lastIndexOf(" ", 220) : 220).trimEnd()}…` : story;
  const organizerName = (campaign.organizerName || "").trim();
  const category = ["Animals", "Business", "Community", "Competitions", "Creative", "Education", "Emergencies", "Environment", "Events", "Faith", "Family", "Funerals & Memorials", "Medical", "Monthly Bills", "Newlyweds", "Other", "Sports", "Travel", "Ukraine Relief", "Volunteer", "Wishes", "Emergency", "Memorial"].find(item => item.toLowerCase() === (campaign.category || "").toLowerCase()) || "Other";
  const legacyIcon = { Emergencies: "Emergency", "Funerals & Memorials": "Memorial" }[category] || category;
  const iconId = ["Medical", "Education", "Emergency", "Community", "Animals", "Memorial", "Environment", "Other"].includes(legacyIcon) ? legacyIcon : "Other";
  const categoryIcon = `<svg class="share-category-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="/category-icons.svg#${iconId}"></use></svg>`;
  const socialIcons = {
    facebook: `<svg class="share-platform-icon" viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M14 21v-8h2.7l.4-3H14V8.2c0-.9.3-1.5 1.6-1.5h1.7V4.1c-.3 0-1.3-.1-2.5-.1-2.5 0-4.1 1.5-4.1 4.3V10H8v3h2.7v8z"/></svg>`,
    whatsapp: `<svg class="share-platform-icon" viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M20 11.6a8 8 0 0 1-12 6.9L4 20l1.5-4a8 8 0 1 1 14.5-4.4Z"/><path d="M8.8 8.3c.4 3 2.4 5 5.4 5.9l1.2-1.2 1.6.8c.1 1.1-.7 2-1.8 2-4-.4-7.5-3.9-7.9-7.8 0-1.1.9-1.9 2-1.8l.8 1.6Z"/></svg>`,
    tiktok: `<svg class="share-platform-icon" viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"><path d="M14 4v11.2a3.7 3.7 0 1 1-3.7-3.7M14 4c.5 2.8 2.2 4.3 5 4.5"/></svg>`,
    youtube: `<svg class="share-platform-icon" viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linejoin="round"><path d="M3 8c0-1.5 1-2.5 2.5-2.6A89 89 0 0 1 12 5c2.4 0 4.6.1 6.5.4C20 5.5 21 6.5 21 8v8c0 1.5-1 2.5-2.5 2.6-4.3.5-8.7.5-13 0C4 18.5 3 17.5 3 16Z"/><path fill="currentColor" stroke="none" d="m10 8.5 6 3.5-6 3.5Z"/></svg>`
  };
  const previousOverflow = document.body.style.overflow;
  document.body.style.overflow = "hidden";
  root.innerHTML = `<div class="modal-backdrop share-backdrop" role="presentation"><section class="share-dialog" role="dialog" aria-modal="true" aria-labelledby="share-dialog-title"><button type="button" class="modal-close" aria-label="Close share window">×</button><h2 id="share-dialog-title">Share this fundraiser</h2><p>Help more people discover this fundraiser.</p><div class="share-slides" aria-label="Fundraiser share preview"><div class="share-slide-track"><article class="share-preview share-slide" aria-label="Slide 1 of 2"><div class="share-preview-body"><div class="share-card-brand"><img src="/kindwell-logo.png" alt=""><span>kindwell</span></div><h3>${esc(campaign.title)}</h3><div class="share-preview-organizer">Organized by <strong>${esc(organizerName || "Organizer not specified")}</strong></div><div class="share-preview-progress"><div class="share-progress-ring" style="--pct:${pct}" role="progressbar" aria-label="Fundraiser progress" aria-valuenow="${pct}" aria-valuemin="0" aria-valuemax="100">${categoryIcon}</div><div><strong>${esc(money(campaign.raised))}</strong> raised <span>of ${esc(money(campaign.goal))}</span><small>${pct}% funded</small></div></div></div><div class="share-preview-image"><img src="${esc(campaign.image)}" alt=""><span class="share-preview-donate">Give a little good</span></div></article><article class="share-story-slide share-slide" aria-label="Slide 2 of 2" aria-hidden="true"><div class="share-story-content"><div class="share-card-brand"><img src="/kindwell-logo.png" alt=""><span>kindwell</span></div><span class="share-story-label">THE STORY</span><p>${esc(storyExcerpt || "No story provided yet.")}</p><div class="share-story-author">${esc(organizerName || "Organizer not specified")} <span>· Organizer</span></div><div class="share-story-title">${esc(campaign.title)}</div></div><div class="share-story-image"><img src="${esc(campaign.image)}" alt=""><span aria-hidden="true">“</span></div></article></div></div><div class="share-slide-dots" role="group" aria-label="Choose a preview slide"><button type="button" class="share-slide-dot active" aria-label="Show fundraiser cover" aria-current="true"></button><button type="button" class="share-slide-dot" aria-label="Show fundraiser story"></button></div><label for="share-link">Fundraiser link</label><div class="share-link-row"><input id="share-link" type="text" readonly value="${esc(url)}"><button type="button" class="button" id="share-copy">Copy link</button></div><p class="share-status" role="status" aria-live="polite"></p>${navigator.share ? `<button type="button" class="button button-light share-native">Share fundraiser</button>` : ""}</section></div>`;
  const dialog = root.querySelector(".share-dialog");
  const notice = root.querySelector(".share-status");
  const socialUrls = socialShareUrls(campaign, url);
  root.querySelector(".share-slide-dots").insertAdjacentHTML("afterend", `<div class="share-social"><a class="button button-light" href="${esc(socialUrls.facebook)}" target="_blank" rel="noopener noreferrer">${socialIcons.facebook}Share on Facebook</a><a class="button button-light" href="${esc(socialUrls.whatsapp)}" target="_blank" rel="noopener noreferrer">${socialIcons.whatsapp}Share on WhatsApp</a></div>`);
  root.querySelector(".share-social").insertAdjacentHTML("afterend", `<div class="share-video-actions"><button type="button" class="button button-light" data-video-platform="TikTok">${socialIcons.tiktok}Share to TikTok</button><button type="button" class="button button-light" data-video-platform="YouTube Shorts">${socialIcons.youtube}Share to YouTube</button><button type="button" class="button" id="share-video-download">Download Video</button></div><p class="share-video-instructions" role="status">Download the video, then upload it yourself to TikTok or YouTube Shorts. Copy the fundraiser link to include with your post.</p>`);
  root.querySelector("#share-copy").textContent = "Copy Fundraiser Link";
  const videoInstructions = root.querySelector(".share-video-instructions");
  const videoDownload = root.querySelector("#share-video-download");
  let videoRequest;
  const slides = root.querySelector(".share-slides");
  const track = root.querySelector(".share-slide-track");
  const cards = [...root.querySelectorAll(".share-slide")];
  const slideDots = [...root.querySelectorAll(".share-slide-dot")];
  let activeIndex = 0;
  let timer;
  const showSlide = index => {
    const changed = index !== activeIndex;
    activeIndex = index;
    track.style.transform = `translateX(-${index * 50}%)`;
    cards.forEach((card, cardIndex) => card.setAttribute("aria-hidden", String(cardIndex !== index)));
    slideDots.forEach((dot, index) => {
      if (index === activeIndex) dot.setAttribute("aria-current", "true");
      else dot.removeAttribute("aria-current");
      dot.classList.toggle("active", index === activeIndex);
    });
    clearTimeout(timer);
    const transitionTime = changed && !window.matchMedia("(prefers-reduced-motion: reduce)").matches ? 500 : 0;
    timer = setTimeout(() => showSlide(1 - activeIndex), 5000 + transitionTime);
  };
  const close = () => {
    clearTimeout(timer);
    videoRequest?.abort();
    document.removeEventListener("keydown", handleKey);
    document.body.style.overflow = previousOverflow;
    root.innerHTML = "";
    if (trigger.isConnected) trigger.focus();
  };
  const handleKey = event => {
    if (event.key === "Escape") { event.preventDefault(); close(); return; }
    if (event.key !== "Tab") return;
    const focusable = [...dialog.querySelectorAll("button:not(:disabled), input:not(:disabled), a[href]")];
    if (!dialog.contains(document.activeElement)) { event.preventDefault(); (event.shiftKey ? focusable[focusable.length - 1] : focusable[0]).focus(); }
    else if (event.shiftKey && document.activeElement === focusable[0]) { event.preventDefault(); focusable[focusable.length - 1].focus(); }
    else if (!event.shiftKey && document.activeElement === focusable[focusable.length - 1]) { event.preventDefault(); focusable[0].focus(); }
  };
  document.addEventListener("keydown", handleKey);
  root.querySelector(".modal-close").addEventListener("click", close);
  root.querySelector(".modal-backdrop").addEventListener("click", event => { if (event.target === event.currentTarget) close(); });
  root.querySelector("#share-link").addEventListener("click", event => event.currentTarget.select());
  root.querySelector("#share-copy").addEventListener("click", () => copyFundraiserLink(url, notice));
  root.querySelectorAll("[data-video-platform]").forEach(button => button.addEventListener("click", () => {
    videoInstructions.textContent = button.dataset.videoPlatform === "TikTok"
      ? "Download the video, open TikTok, tap +, and upload it. Copy the fundraiser link to share with your post where supported. Kindwell does not publish for you."
      : "Download the video, open YouTube, tap Create and upload it as a Short. Copy the fundraiser link into your description. Kindwell does not publish for you.";
  }));
  videoDownload.addEventListener("click", async () => {
    videoRequest = new AbortController();
    videoDownload.disabled = true;
    notice.textContent = "Creating your video. This may take a few minutes.";
    try {
      const response = await fetch(`/social-videos/${encodeURIComponent(campaign.slug)}.mp4`, { signal: videoRequest.signal });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.detail || `Video generation failed (${response.status}). Please try again.`);
      }
      const video = await response.blob();
      const objectUrl = URL.createObjectURL(video);
      const link = document.createElement("a");
      link.href = objectUrl;
      link.download = "kindwell-fundraiser.mp4";
      link.click();
      setTimeout(() => URL.revokeObjectURL(objectUrl), 60000);
      notice.textContent = "Video ready. Upload it to your chosen platform.";
    } catch (issue) {
      if (issue.name !== "AbortError") notice.textContent = issue.message || "Couldn't download the video. Please try again.";
    } finally {
      videoDownload.disabled = false;
      videoRequest = null;
    }
  });
  slideDots.forEach((dot, index) => dot.addEventListener("click", () => showSlide(index)));
  let touchStartX = null;
  slides.addEventListener("touchstart", event => { touchStartX = event.touches[0].clientX; }, { passive: true });
  slides.addEventListener("touchend", event => {
    if (touchStartX === null) return;
    const distance = event.changedTouches[0].clientX - touchStartX;
    touchStartX = null;
    if (Math.abs(distance) > 40) showSlide(distance < 0 ? 1 : 0);
  }, { passive: true });
  slides.addEventListener("touchcancel", () => { touchStartX = null; }, { passive: true });
  showSlide(0);
  root.querySelector(".share-native")?.addEventListener("click", async () => {
    try { await navigator.share({ title: campaign.title, url }); }
    catch (issue) { if (issue.name !== "AbortError") notice.textContent = "Couldn't open sharing. Please copy the link instead."; }
  });
  root.querySelector(".modal-close").focus();
}

function slugify(value) {
  return String(value ?? "").trim().toLowerCase().normalize("NFKD").replace(/[^\w\s-]/g, "").replace(/\s+/g, "-").replace(/-+/g, "-").replace(/^-|-$/g, "");
}

function setupLocationPicker(countrySelect, regionWrap, regionSelect, cityInput, savedLocation) {
  const countries = (typeof COUNTRIES !== "undefined" ? COUNTRIES : []);
  const regions = (typeof REGIONS !== "undefined" ? REGIONS : {});
  countrySelect.innerHTML = `<option value="">Choose a country</option>` + countries.map(country => `<option value="${esc(country)}">${esc(country)}</option>`).join("");
  const fillRegions = country => {
    const list = regions[country] || [];
    regionWrap.hidden = list.length === 0;
    regionSelect.innerHTML = `<option value="">Choose a state or region</option>` + list.map(region => `<option value="${esc(region)}">${esc(region)}</option>`).join("");
  };
  countrySelect.addEventListener("change", () => fillRegions(countrySelect.value));
  if (!savedLocation) return;
  const parts = savedLocation.split(",").map(part => part.trim()).filter(Boolean);
  const country = parts.find(part => countries.includes(part));
  if (country) {
    countrySelect.value = country;
    fillRegions(country);
    const region = parts.find(part => (regions[country] || []).includes(part));
    if (region) regionSelect.value = region;
    const city = parts.filter(part => part !== country && part !== region);
    if (city.length) cityInput.value = city.join(", ");
  } else {
    cityInput.value = savedLocation;
  }
}

function organizerProfileLink(campaign) {
  const name = (campaign.organizerName || "").trim();
  if (!name) return "";
  const slug = slugify(name);
  if (!slug) return "";
  const photo = campaign.organizerProfileImage || campaign.image;
  return `<div class="organizer-line"><a class="organizer-badge" href="/people/${encodeURIComponent(slug)}"><img src="${esc(photo)}" alt="${esc(name)} profile photo" loading="lazy"><span><strong>${esc(name)}</strong><small>${esc(campaign.organizerLocation || "Organizer")}</small></span></a></div>`;
}

function cardMarkup(campaign, index) {
  const href = `/fundraisers/${encodeURIComponent(campaign.slug)}`;
  return `<article class="campaign-card" data-card-slug="${esc(campaign.slug)}" tabindex="0" role="button" aria-label="Donate to ${esc(campaign.title)}" style="animation-delay:${index * 70}ms"><a class="card-image-link" href="${href}" tabindex="-1" aria-hidden="true"><img src="${esc(campaign.image)}" alt="" loading="lazy"></a><div class="card-body"><div class="card-kicker">${esc(campaign.category || "Community")}</div><h3><a href="${href}">${esc(campaign.title)}</a></h3>${organizerProfileLink(campaign)}<p class="card-summary">${esc(campaign.summary)}</p><div class="raised-line"><span><strong>${money(campaign.raised)}</strong> raised</span><span>of ${money(campaign.goal)}</span></div><div class="progress-track" role="progressbar" aria-label="${progress(campaign)} percent funded" aria-valuenow="${progress(campaign)}" aria-valuemin="0" aria-valuemax="100"><div class="progress-fill" style="width:${progress(campaign)}%"></div></div><div class="card-foot"><span class="donor-count">${Number(campaign.donations).toLocaleString()} Kindwell gifts${campaign.reportedDonations ? ` · ${Number(campaign.reportedDonations).toLocaleString()} Kindwell gifts ` : ""}</span><a class="button" href="${href}">Donate</a></div></div></article>`;
}

function card(campaign, index) {
  const href = `/fundraisers/${encodeURIComponent(campaign.slug)}#comment-form`;
  return cardMarkup(campaign, index).replace("</article>", `<a class="card-comment" href="${href}" data-comment-slug="${esc(campaign.slug)}" data-comment-title="${esc(campaign.title)}" aria-label="Comment on ${esc(campaign.title)}"><svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M21 11.5a8.5 8.5 0 0 1-8.5 8.5H5l1.5-3A8.5 8.5 0 1 1 21 11.5Z"/></svg><span>Comment</span></a></article>`);
}

document.addEventListener("click", event => {
  const link = event.target.closest("a[data-comment-slug]");
  if (!link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
  event.preventDefault();
  openCommentDialog(link);
});

function commentMarkup(item) {
  return `<article class="comment"><div class="comment-header"><span class="comment-avatar" aria-hidden="true"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="12" cy="8" r="3.5"/><path d="M5 20c0-4 3-6 7-6s7 2 7 6"/></svg></span><div class="comment-author"><strong>${esc(item.name)}</strong><time datetime="${esc(item.createdAt)}">${esc(new Date(item.createdAt).toLocaleString())}</time></div></div><p>${esc(item.body)}</p></article>`;
}

function postComment(slug, name, body, email = "") {
  return request(`/api/fundraisers/${encodeURIComponent(slug)}/comments`, { method: "POST", body: JSON.stringify({ name, email, body }) });
}

function openCommentDialog(link) {
  let root = document.querySelector("#modal-root");
  if (!root) {
    document.body.insertAdjacentHTML("beforeend", `<div id="modal-root"></div>`);
    root = document.querySelector("#modal-root");
  }
  const previousOverflow = document.body.style.overflow;
  document.body.style.overflow = "hidden";
  root.innerHTML = `<div class="modal-backdrop" role="presentation"><section class="auth-wrap" role="dialog" aria-modal="true" aria-labelledby="comment-dialog-title"><div class="auth-panel"><button type="button" class="modal-close" aria-label="Close comment window">×</button><h1 id="comment-dialog-title">Leave a comment</h1><p>${esc(link.dataset.commentTitle)}</p><form class="admin-form" id="comment-dialog-form"><label for="comment-dialog-name">Your name</label><input id="comment-dialog-name" autocomplete="name" maxlength="100" required><label for="comment-dialog-email">Email (optional, private)</label><input id="comment-dialog-email" type="email" autocomplete="email" maxlength="254"><label for="comment-dialog-body">Your comment</label><textarea id="comment-dialog-body" maxlength="2000" required></textarea><p class="secure-copy">Your name and comment are public. Email stays private and is only used if the team replies.</p><button class="button" type="submit">Send comment</button><p class="notice" role="status" aria-live="polite"></p></form></div></section></div>`;
  const dialog = root.querySelector('[role="dialog"]');
  let active = true;
  const close = () => {
    active = false;
    document.removeEventListener("keydown", handleKey);
    document.body.style.overflow = previousOverflow;
    root.innerHTML = "";
    if (link.isConnected) link.focus();
  };
  const handleKey = event => {
    if (event.key === "Escape") { event.preventDefault(); close(); return; }
    if (event.key !== "Tab") return;
    const focusable = [...dialog.querySelectorAll("button:not(:disabled), input:not(:disabled), textarea:not(:disabled), a[href]")];
    if (!focusable.length) return;
    if (!dialog.contains(document.activeElement)) { event.preventDefault(); (event.shiftKey ? focusable[focusable.length - 1] : focusable[0]).focus(); }
    else if (event.shiftKey && document.activeElement === focusable[0]) { event.preventDefault(); focusable[focusable.length - 1].focus(); }
    else if (!event.shiftKey && document.activeElement === focusable[focusable.length - 1]) { event.preventDefault(); focusable[0].focus(); }
  };
  document.addEventListener("keydown", handleKey);
  root.querySelector(".modal-close").addEventListener("click", close);
  root.querySelector(".modal-backdrop").addEventListener("click", event => { if (event.target === event.currentTarget) close(); });
  root.querySelector("#comment-dialog-form").addEventListener("submit", async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    const notice = form.querySelector(".notice");
    button.disabled = true;
    notice.textContent = "Sending comment...";
    try {
      const comment = await postComment(link.dataset.commentSlug, form.querySelector("#comment-dialog-name").value, form.querySelector("#comment-dialog-body").value, form.querySelector("#comment-dialog-email").value);
      if (!active) return;
      form.outerHTML = `<div class="comment-dialog-result"><p role="status">Your comment has been posted.</p>${commentMarkup(comment)}<a class="button" href="${esc(link.getAttribute("href"))}">View all comments</a></div>`;
      root.querySelector(".comment-dialog-result a").focus();
    } catch (issue) {
      if (active) { notice.textContent = issue.message; button.disabled = false; }
    }
  });
  root.querySelector("#comment-dialog-name").focus();
}

function setupCardNavigation(root, availableCampaigns) {
  if (!root || root.dataset.cardNavigationBound) return;
  root.dataset.cardNavigationBound = "true";
  if (!document.querySelector("#modal-root")) {
    document.body.insertAdjacentHTML("beforeend", `<div id="modal-root"></div>`);
  }
  const openCardDonation = cardElement => {
    const campaign = availableCampaigns.find(item => item.slug === cardElement.dataset.cardSlug);
    if (campaign) openDonation(campaign);
  };
  root.addEventListener("click", event => {
    if (event.target.closest("a, button, input, select, textarea")) return;
    const cardElement = event.target.closest("[data-card-slug]");
    if (cardElement) openCardDonation(cardElement);
  });
  root.addEventListener("keydown", event => {
    if (event.target !== event.currentTarget && event.target.closest("a, button, input, select, textarea")) return;
    if (event.key !== "Enter" && event.key !== " ") return;
    const cardElement = event.target.closest("[data-card-slug]");
    if (!cardElement) return;
    event.preventDefault();
    openCardDonation(cardElement);
  });
}

async function renderHome() {
  try { campaigns = await request("/api/fundraisers"); } catch { campaigns = []; }
  document.title = "Kindwell — Good things grow together";
  appRoot.innerHTML = `${header()}<main id="home"><section class="hero"><div class="hero-inner"><div class="hero-copy"><span class="eyebrow">Good things grow together</span><h1>Together, We Can Make a Difference.</h1><p>When a neighbor needs a hand, a community can change everything. Find a cause close to your heart and help move it forward.</p><form class="search-form" id="search-form" role="search"><svg class="search-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true"><circle cx="10.8" cy="10.8" r="6.8"/><path d="m16 16 5 5"/></svg><label class="sr-only" for="campaign-search">Search fundraisers</label><input id="campaign-search" name="q" placeholder="Try “community garden”" autocomplete="off"><button class="button" type="submit">Search</button></form><div class="hero-chips" aria-label="Browse by category"><span>Popular:</span>${["Medical", "Emergency", "Education", "Environment", "Community"].map(c => `<a href="/fundraisers?category=${encodeURIComponent(c)}">${c}</a>`).join("")}</div><div class="hero-actions"><a class="button" href="/fundraisers">Browse fundraisers</a><a class="button button-ghost" href="/#how-it-works">How it works</a></div><div class="hero-note">Every contribution is handled securely by Paymentwings.</div></div><div class="hero-photo"><img src="https://images.unsplash.com/photo-1531206715517-5c0ba140b2b8?auto=format&fit=crop&w=1200&q=85" alt="Neighbors gather around a shared community project" fetchpriority="high"><div class="photo-caption"><span class="caption-icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M12 21s-8-4.5-8-11a4.5 4.5 0 0 1 8-2.8A4.5 4.5 0 0 1 20 10c0 6.5-8 11-8 11Z"/><path d="M12 7v8m-3-3h6"/></svg></span><span class="caption-text">A little help goes a long way<small>Real people. Local impact. Shared hope.</small></span></div></div></div></section><section class="proof-strip" aria-label="Kindwell impact"><div class="proof-inner"><div class="proof-item"><strong>${campaigns.length}</strong><span>active fundraisers</span></div></div></section><section class="section" id="fundraisers"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Causes to care about</span><h2>Stories moving forward</h2></div><p>Meet the people and projects making good things happen, one thoughtful gift at a time.</p></div><button class="worldwide-btn" id="open-filter" type="button" aria-haspopup="dialog">🌐 Happening worldwide <span aria-hidden="true">⌄</span></button><div class="campaign-grid" id="campaign-grid">${campaigns.slice(0, 6).map(card).join("") || `<div class="empty-state">Fundraisers are having trouble loading. Please refresh to try again.</div>`}</div><div class="start-cta"><h3>Have a cause of your own?</h3><p>Tell us your story and we'll help you get started.</p><a class="button" href="/start/1">Start Kindwell fundraiser</a></div></div></section>${lane()}<section class="section categories-section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Browse by category</span><h2>Find a cause that moves you</h2></div><a class="button view-more-btn" href="/categories">View more <span aria-hidden="true">→</span></a></div><div class="category-grid">${[["Medical","Help with care, recovery and treatment","M12 21s-8-4.5-8-11a4.5 4.5 0 0 1 8-2.8A4.5 4.5 0 0 1 20 10c0 6.5-8 11-8 11Z"],["Emergency","Support neighbors in urgent need","M12 3 2 21h20L12 3Zm0 6v5m0 3v.5"],["Education","Open doors to learning","M3 9l9-5 9 5-9 5-9-5Zm4 3v5c0 0 2.5 2 5 2s5-1 5-2v-5"],["Environment","Protect and restore our shared places","M5 19c0-8 5-13 14-14 0 9-5 14-13 14m0 0c1-4 4-7 8-9"],["Community","Strengthen the places we live","M3 11l9-7 9 7v9H3v-9Zm6 9v-6h6v6"]].map(([n,d,p]) => `<a class="category-tile" href="/fundraisers?category=${n}"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true"><path d="${p}"/></svg><h3>${n}</h3><p>${d}</p></a>`).join("")}</div></div></section><section class="how-section" id="how-it-works"><div class="page-wrap"><div class="how-heading"><span class="eyebrow">Simple by design</span><h2>Giving should feel good.</h2><p>A few easy steps can help a good thing go a little further.</p></div><div class="steps"><article class="step"><span class="step-number">01</span><h3>Find your reason</h3><p>Explore community-led fundraisers and choose a story that matters to you.</p></article><article class="step"><span class="step-number">02</span><h3>Give with confidence</h3><p>Choose an amount and complete your gift through Paymentwings's secure checkout.</p></article><article class="step"><span class="step-number">03</span><h3>Be part of the good</h3><p>Confirmed gifts are recorded transparently and shared with the campaign community.</p></article></div></div></section><section class="section trust-section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Giving with confidence</span><h2>Built on transparency</h2></div><p>Plain answers about how your gift is handled.</p></div><div class="trust-grid"><article><h3>Secure payments</h3><p>Card details are entered on Paymentwings's hosted checkout and never touch our servers.</p></article><article><h3>Honest totals</h3><p>Only confirmed payments count. Amounts reported from before Kindwell are labeled separately.</p></article><article><h3>Campaign updates</h3><p>Organizers post updates so you can see how a story moves forward.</p></article></div><div class="faq"><details><summary>Is my donation secure?</summary><p>Yes. Payments are processed by Paymentwings over an encrypted connection.</p></details><details><summary>When does a gift appear on a campaign?</summary><p>After Paymentwings confirms the payment, usually within moments.</p></details><details><summary>Who can I contact for help?</summary><p>Email <a href="mailto:hello@kindwell.care">hello@kindwell.care</a>.</p></details></div></div></section><section class="section why-section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Why Kindwell</span><h2>Giving made simple and safe</h2></div></div><div class="why-grid"><article><h3>Start a fundraiser</h3><p>Have a cause that needs support? <a href="mailto:hello@kindwell.care?subject=Start%20a%20fundraiser">Tell us your story</a> and our team will help you get started.</p></article><article><h3>Share with your people</h3><p>Every fundraiser has its own page you can share by link, message or social media.</p></article><article><h3>Transparent records</h3><p>Every confirmed gift is recorded in a permanent ledger and reported openly.</p></article><article><h3>Friendly support</h3><p>Questions about a gift or a campaign? Our team is a message away at hello@kindwell.care.</p></article></div></div></section><section class="closing-band" id="about"><div class="closing-inner"><div><h2>Care is something we do together.</h2><p>Kindwell brings thoughtful people closer to causes that matter.</p></div><a class="button" href="/#fundraisers">Explore fundraisers <span aria-hidden="true">→</span></a></div></section></main>${footer()}`;
  document.querySelector("#campaign-grid").insertAdjacentHTML("afterend", `<div class="campaign-more"><a class="text-link" href="/fundraisers">View more <span aria-hidden="true">→</span></a></div>`);
  document.querySelector("#home").insertAdjacentHTML("beforeend", `<section class="community-video-section" aria-labelledby="community-video-title"><div class="page-wrap community-video-inner"><div class="community-video-copy"><span class="eyebrow">Good things grow together</span><h2 id="community-video-title">A little help goes a long way.</h2><p>See how small acts of kindness bring people together.</p><p class="community-video-note">The video plays muted. Use the controls to turn on sound.</p></div><video class="community-video" controls controlslist="nodownload" loop muted playsinline preload="metadata" aria-label="Kindwell community video"><source src="/kindwell-community.mp4" type="video/mp4">Your browser does not support video playback.</video></div></section>`);
  document.querySelector("#open-filter").addEventListener("click", openFilterSheet);
  startLane();
  const communityVideo = document.querySelector(".community-video");
  if (!window.matchMedia("(prefers-reduced-motion: reduce)").matches) {
    const playVideo = () => communityVideo.play().catch(error => console.warn("Video autoplay was unavailable:", error));
    if ("IntersectionObserver" in window) {
      const observer = new IntersectionObserver(entries => {
        if (entries.some(entry => entry.isIntersecting)) { observer.disconnect(); playVideo(); }
      }, { threshold: 0.25 });
      observer.observe(communityVideo);
    } else {
      communityVideo.autoplay = true;
    }
  }
  const proofItems = document.querySelectorAll(".proof-item");
  document.querySelectorAll(".hero-note, .steps .step:nth-child(2) p, .trust-grid article:first-child p, .faq details p").forEach(element => {
    element.textContent = element.textContent.replaceAll("Paymentwings", "1pay.cx");
  });
  document.querySelector(".hero-chips > span").textContent = "Browse:";
  proofItems[0].firstElementChild.textContent = "One act of Kindness Change Lives";
  proofItems[0].lastElementChild.textContent = "1B+ raised over the years";
  document.querySelectorAll(".categories-section .category-tile").forEach(tile => {
    const found = CATEGORY_LIST.find(item => item[0] === tile.querySelector("h3").textContent);
    const svg = tile.querySelector("svg");
    if (found && svg) svg.outerHTML = `<span class="category-emoji" aria-hidden="true">${found[2]}</span>`;
  });
  document.querySelector("#search-form").addEventListener("submit", event => {
    event.preventDefault();
    const query = document.querySelector("#campaign-search").value.trim();
    const grid = document.querySelector("#campaign-grid");
    grid.innerHTML = `<div class="empty-state">Searching fundraisers…</div>`;
    document.querySelector("#fundraisers").scrollIntoView({ behavior: "smooth" });
    const params = new URLSearchParams({ q: query, pageSize: "24", sort: "featured" });
    request(`/api/fundraisers/search?${params}`)
      .then(result => { campaigns = result.items; grid.innerHTML = campaigns.length ? campaigns.map(card).join("") : `<div class="empty-state">No fundraisers matched “${esc(query)}”. Try another search.</div>`; })
      .catch(() => { grid.innerHTML = `<div class="empty-state">Fundraiser search is temporarily unavailable. Please try again.</div>`; });
  });
  setupCardNavigation(document.querySelector("#campaign-grid"), campaigns);
  setupMenu();
}

function setupMenu() {
  const button = document.querySelector(".mobile-menu");
  const nav = document.querySelector(".main-nav");
  button?.addEventListener("click", () => {
    const expanded = button.getAttribute("aria-expanded") === "true";
    button.setAttribute("aria-expanded", String(!expanded));
    nav.classList.toggle("open", !expanded);
  });
  nav?.querySelectorAll("a").forEach(link => link.addEventListener("click", () => { nav.classList.remove("open"); button?.setAttribute("aria-expanded", "false"); }));
}

async function renderDetail(slug) {
  document.title = "Fundraiser | Kindwell";
  let data;
  try { data = await request(`/api/fundraisers/${encodeURIComponent(slug)}`); }
  catch { appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><div class="auth-panel"><span class="auth-icon">!</span><h1>We couldn't find that fundraiser.</h1><p>It may have ended or the link may have changed.</p><a class="button" href="/#fundraisers">Browse fundraisers</a></div></main>${footer()}`; setupMenu(); return; }
  const campaign = data.campaign;
  document.title = `${campaign.title} | Kindwell`;
  const pct = progress(campaign);
  const organizerMarkup = organizerProfileLink(campaign);
  const updatesMarkup = `<section class="campaign-updates"><h2>Updates from this fundraiser</h2>${data.updates.length ? data.updates.map(update => `<article class="campaign-update"><time datetime="${esc(update.date)}">${new Date(update.date).toLocaleDateString()}</time><h3>${esc(update.title)}</h3><p>${esc(update.body)}</p></article>`).join("") : `<p class="donor-count">The organizer hasn't shared any updates yet.</p>`}</section>`;
  appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><p class="breadcrumbs"><a href="/">Home</a> / <a href="/#fundraisers">Fundraisers</a> / ${esc(campaign.title)}</p><div class="detail-layout"><article class="detail-main"><h1>${esc(campaign.title)}</h1>${organizerMarkup || ""}<img class="detail-cover" src="${esc(campaign.image)}" alt="Image for ${esc(campaign.title)}"><h2>Why this matters</h2><p class="detail-story">${esc(campaign.story)}</p><div class="share-row"><button id="share-button" type="button">Share fundraiser</button><button id="copy-button" type="button">Copy link</button></div></article><aside class="detail-sidebar"><div class="raised-line"><span><strong>${money(campaign.raised)}</strong> raised</span><span>of ${money(campaign.goal)}</span></div><div class="progress-track" role="progressbar" aria-valuenow="${pct}" aria-valuemin="0" aria-valuemax="100" aria-label="${pct} percent funded"><div class="progress-fill" style="width:${pct}%"></div></div><div class="detail-stat">${campaign.donations} confirmed gifts · ${pct}% of goal</div><button class="button" id="open-donate">Donate</button><h3>Recent gifts</h3>${data.recentDonations.length ? data.recentDonations.map(donation => `<div class="donation-row"><span>${esc(donation.name)}</span><strong>${money(donation.amount)}</strong></div>`).join("") : `<p class="donor-count">No gifts have been confirmed through Kindwell yet.</p>`}<p class="trust-note">Some campaign totals may include support received before Kindwell; the donation count and recent gifts here show only donations confirmed through this site. Gifts are processed securely by our payment partner. Kindwell does not store card details. Our payment partner deducts processing fees from the payment; the exact fee depends on country and payment method and is shown at checkout. Refund requests may be submitted to <a href="mailto:hello@kindwell.care">hello@kindwell.care</a> within 30 days and are reviewed individually; our payment partner's processing fees may not be refundable.</p></aside></div></main>${footer()}<div id="modal-root"></div>`;
  appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><p class="breadcrumbs"><a href="/">Home</a> / <a href="/#fundraisers">Fundraisers</a> / ${esc(campaign.title)}</p><div class="detail-layout"><article class="detail-main"><h1>${esc(campaign.title)}</h1>${organizerMarkup || ""}<img class="detail-cover" src="${esc(campaign.image)}" alt="Image for ${esc(campaign.title)}"><h2>Why this matters</h2><p class="detail-story">${esc(campaign.story)}</p><div class="share-row"><button id="share-button" type="button">Share fundraiser</button><button id="copy-button" type="button">Copy link</button></div></article><aside class="detail-sidebar"><div class="raised-line"><span><strong>${money(campaign.raised)}</strong> raised</span><span>of ${money(campaign.goal)}</span></div><div class="progress-track" role="progressbar" aria-valuenow="${pct}" aria-valuemin="0" aria-valuemax="100" aria-label="${pct} percent funded"><div class="progress-fill" style="width:${pct}%"></div></div><div class="detail-stat">${campaign.donations} gifts confirmed through Kindwell${campaign.reportedDonations ? ` · ${campaign.reportedDonations} reported before Kindwell` : ""} · ${pct}% of goal</div><button class="button" id="open-donate">Donate</button><h3>Recent gifts</h3>${data.recentDonations.length ? data.recentDonations.map(donation => `<div class="donation-row"><span>${esc(donation.name)}</span><strong>${money(donation.amount)}</strong></div>`).join("") : `<p class="donor-count">No gifts have been confirmed through Kindwell yet.</p>`}<p class="trust-note">Your gift is processed over an encrypted connection, and Kindwell never stores your card details. A small processing fee is taken from each gift and shown before you pay. Questions about a donation? Contact us at <a href="mailto:hello@kindwell.care">hello@kindwell.care</a>.</p></aside></div></main>${footer()}<div id="modal-root"></div>`;
  setupMenu();
  document.querySelector(".detail-sidebar").remove();
  const latest = data.recentDonations[0];
  const ring = `<span class="ring" style="--pct:${pct}" aria-label="${pct} percent funded"><b>${pct}%</b></span>`;
  const main = document.querySelector(".detail-main");
  main.querySelector("h1").remove();
  main.querySelector(".detail-cover").replaceWith(Object.assign(document.createElement("div"), { className: "hero-photo", innerHTML: `<img src="${esc(campaign.image)}" alt="Image for ${esc(campaign.title)}"><div class="hero-shade"></div>${campaign.organizerName ? `<span class="hero-organizer">${esc(campaign.organizerName)}</span>` : ""}<h1>${esc(campaign.title)}</h1>` }));
  main.insertAdjacentHTML("afterbegin", `<div class="ring-row">${ring}<div><strong>${money(campaign.raised)} raised</strong> of ${money(campaign.goal)}<small>${Number(campaign.donations + (campaign.reportedDonations || 0)).toLocaleString()} donations</small></div></div>`);
  document.querySelector(".site-footer").insertAdjacentHTML("beforebegin", `<div class="donate-bar">${ring}<div class="donate-bar-text"><strong>${money(campaign.raised)} raised</strong> of ${money(campaign.goal)}${latest ? `<small>${esc(latest.name)} donated ${money(latest.amount)}</small>` : ""}</div><div class="donate-bar-actions"><button class="pill pill-donate" id="bar-donate" type="button">Donate</button><button class="pill pill-share" id="bar-share" type="button">Share</button></div></div>`);
  document.querySelector("#bar-donate").addEventListener("click", () => openDonation(campaign));
  document.querySelector("#bar-share").addEventListener("click", event => openShareDialog(campaign, event.currentTarget));
  if (data.photos?.length) main.insertAdjacentHTML("beforeend", `<section class="fundraiser-photos" aria-label="More fundraiser photos"><h2>More photos</h2><div>${data.photos.map(photo => `<img src="${esc(photo.image)}" alt="${esc(photo.alt)}" loading="lazy">`).join("")}</div></section>`);
  main.insertAdjacentHTML("beforeend", updatesMarkup);
  setupComments(campaign.slug);
  document.querySelector("#share-button").addEventListener("click", event => openShareDialog(campaign, event.currentTarget));
  document.querySelector("#copy-button").addEventListener("click", async event => {
    const button = event.currentTarget;
    try {
      if (!navigator.clipboard?.writeText) throw new Error("Clipboard unavailable");
      await navigator.clipboard.writeText(fundraiserUrl(campaign));
      button.textContent = "Link copied";
    } catch {
      openShareDialog(campaign, button);
      document.querySelector(".share-status").textContent = "Couldn't copy the link. Please select and copy it manually.";
    }
  });
}

function setupComments(slug) {
  const endpoint = `/api/fundraisers/${encodeURIComponent(slug)}/comments`;
  document.querySelector(".detail-main").insertAdjacentHTML("beforeend", `<section class="comments-section"><h2>Comments</h2><form id="comment-form" class="admin-form"><label for="comment-name">Your name</label><input id="comment-name" maxlength="100" autocomplete="name" required><label for="comment-email">Email (optional, private)</label><input id="comment-email" type="email" maxlength="254" autocomplete="email"><label for="comment-body">Your comment</label><textarea id="comment-body" maxlength="2000" required></textarea><p class="donor-count">Your name and comment are public. Email stays private and is only used if the team replies.</p><button class="button" type="submit">Send comment</button><p class="notice" id="comment-notice" role="status" aria-live="polite"></p></form><div id="comments-list" aria-live="polite"></div><div class="report-presets" id="comments-pagination"></div></section>`);
  const notice = document.querySelector("#comment-notice");
  const loadComments = async (page = 1) => {
    try {
      const result = await request(`${endpoint}?page=${page}`);
      document.querySelector("#comments-list").innerHTML = result.items.map(commentMarkup).join("") || `<p class="donor-count">No comments yet. Be the first to share a message.</p>`;
      const pagination = document.querySelector("#comments-pagination");
      pagination.innerHTML = `<button type="button" data-page="${page - 1}" ${page <= 1 ? "disabled" : ""}>Previous</button><span>Page ${page}</span><button type="button" data-page="${page + 1}" ${result.hasMore ? "" : "disabled"}>Next</button>`;
      pagination.querySelectorAll("button").forEach(button => button.addEventListener("click", () => void loadComments(Number(button.dataset.page))));
    } catch (issue) { notice.textContent = `Unable to load comments: ${issue.message}`; }
  };
  document.querySelector("#comment-form").addEventListener("submit", async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector("button");
    button.disabled = true;
    notice.textContent = "Sending comment...";
    try {
      await postComment(slug, document.querySelector("#comment-name").value, document.querySelector("#comment-body").value, document.querySelector("#comment-email").value);
      form.reset();
      notice.textContent = "Your comment has been posted.";
      await loadComments(1);
    } catch (issue) { notice.textContent = issue.message; }
    finally { button.disabled = false; }
  });
  void loadComments();
  if (location.hash === "#comment-form") document.querySelector("#comment-name").focus();
}

function openDonation(campaign) {
  const root = document.querySelector("#modal-root");
  document.body.style.overflow = "hidden";
  root.innerHTML = `<div class="modal-backdrop" role="presentation"><section class="auth-wrap" role="dialog" aria-modal="true" aria-labelledby="donate-title"><div class="auth-panel"><button type="button" class="modal-close" aria-label="Close donation window">×</button><h1 id="donate-title">Donate</h1><p>Your gift will support “${esc(campaign.title)}”.</p><form id="donation-form"><label for="donor-currency">Currency</label><select id="donor-currency"><option value="USD">USD</option></select><div class="payment-options" id="amount-options"></div><label class="sr-only" for="custom-amount">Custom gift amount</label><div class="donate-custom"><span id="currency-symbol">$</span><input id="custom-amount" type="number" min="1" max="100000000" step="0.01" placeholder="Enter another amount" inputmode="decimal"></div><p class="secure-copy" id="usd-estimate" aria-live="polite"></p><label for="donor-name">Name (optional)</label><input id="donor-name" maxlength="80" placeholder="Your name"><label for="donor-email">Email (for your payment receipt)</label><input id="donor-email" type="email" maxlength="254" required autocomplete="email" placeholder="you@example.com">  <div class="form-checks"><label><input id="anonymous" type="checkbox"> Give anonymously</label></div><div class="card-payment-choice"><span aria-hidden="true"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><rect x="3" y="5" width="18" height="14" rx="2"/><path d="M3 10h18"/></svg></span><span><strong>Card</strong></span></div><button class="button" type="submit">Continue to secure card checkout</button><p class="notice" id="donate-error" role="alert"></p></form></div></section></div>`;
  root.querySelector("#donation-form > button[type=submit]").textContent = "Donate securely";
  let closed = false;
  let checkoutWindow = null;
  let pollTimer = null;
  const closeDialog = () => {
    closed = true;
    clearTimeout(pollTimer);
    if (checkoutWindow && !checkoutWindow.closed) checkoutWindow.close();
    root.innerHTML = "";
    document.body.style.overflow = "";
    document.removeEventListener("keydown", handleEscape);
  };
  const handleEscape = event => { if (event.key === "Escape") closeDialog(); };
  document.addEventListener("keydown", handleEscape);
  const currencySelect = root.querySelector("#donor-currency");
  const amountOptions = root.querySelector("#amount-options");
  const estimate = root.querySelector("#usd-estimate");
  const customInput = root.querySelector("#custom-amount");
  let rates = null;
  const unitsPerUsd = code => code === "USD" ? 1 : Number(rates?.currencies.find(item => item.code === code)?.unitsPerUsd);
  const currentMinor = () => { const custom = Number(customInput.value); return custom > 0 ? Math.round(custom * 100) : Number(amountOptions.querySelector(".selected")?.dataset.amount || 0); };
  const updateEstimate = () => { estimate.textContent = ""; };
  const renderPresets = () => {
    const code = currencySelect.value;
    const rate = unitsPerUsd(code);
    const presets = DONATION_PRESETS[code] || [25, 50, 100, 250].map(value => Math.max(1, Math.round(value * rate)));
    amountOptions.innerHTML = presets.map((value, index) => `<button class="amount-choice${index === 0 ? " selected" : ""}" type="button" data-amount="${value * 100}">${esc(formatCurrency(value * 100, code))}</button>`).join("");
    amountOptions.querySelectorAll(".amount-choice").forEach(button => button.addEventListener("click", () => { amountOptions.querySelectorAll(".amount-choice").forEach(item => item.classList.remove("selected")); button.classList.add("selected"); customInput.value = ""; updateEstimate(); }));
    root.querySelector("#currency-symbol").textContent = new Intl.NumberFormat(undefined, { style: "currency", currency: code }).formatToParts(0).find(part => part.type === "currency")?.value || code;
    customInput.value = "";
    updateEstimate();
  };
  currencySelect.addEventListener("change", renderPresets);
  customInput.addEventListener("input", () => { if (customInput.value) amountOptions.querySelectorAll(".amount-choice").forEach(item => item.classList.remove("selected")); updateEstimate(); });
  renderPresets();
  request("/api/rates").then(data => {
    rates = data;
    currencySelect.innerHTML = data.currencies.map(item => `<option value="${esc(item.code)}">${esc(item.code)}</option>`).join("");
    currencySelect.value = data.suggestedCurrency;
    renderPresets();
  }).catch(() => { rates = null; });
  root.querySelector(".modal-close").addEventListener("click", closeDialog);
  root.querySelector(".modal-backdrop").addEventListener("click", event => { if (event.target.classList.contains("modal-backdrop")) closeDialog(); });
  const waitForPayment = order => {
    root.querySelector(".auth-panel").innerHTML = `<button type="button" class="modal-close" aria-label="Close donation window">×</button><h1 id="donate-title">Complete your payment</h1><p>${esc(formatCurrency(Math.round(order.amount * 100), order.currency))} to “${esc(order.campaign)}”</p><p class="secure-copy">Complete your payment in the separate secure 1pay.cx window. Kindwell never receives your card details or verification codes.</p><p id="checkout-status" role="status" aria-live="polite">Waiting for 1pay.cx to confirm your payment.</p><a class="button" href="${esc(order.url)}" target="_blank" rel="noopener noreferrer">Open 1pay.cx checkout</a><button type="button" class="button button-light" id="check-payment">Check payment status</button><button type="button" class="button button-light" id="close-payment">Close</button>`;
    const status = root.querySelector("#checkout-status");
    const checkButton = root.querySelector("#check-payment");
    const checkoutLink = root.querySelector("a.button");
    const deadline = Date.now() + 10 * 60 * 1000;
    let checking = false;
    let finished = false;
    const check = async () => {
      if (closed || checking || finished) return;
      clearTimeout(pollTimer);
      checking = true;
      checkButton.disabled = true;
      try {
        const result = await request(`/api/donations/status/${encodeURIComponent(order.txRef)}`);
        if (closed) return;
        if (result.confirmed) {
          finished = true;
          status.textContent = `Your ${formatCurrency(result.originalAmount, result.currency)} gift to ${result.campaign} is confirmed. Thank you!`;
          checkoutLink.remove();
          checkButton.remove();
          if (checkoutWindow && !checkoutWindow.closed) checkoutWindow.close();
        } else if (result.failed) {
          finished = true;
          status.textContent = "1pay.cx could not complete this payment. No gift was recorded.";
          checkoutLink.remove();
          checkButton.remove();
        } else {
          status.textContent = "Waiting for 1pay.cx to confirm your payment. Closing this window does not cancel the payment.";
        }
      } catch {
        if (!closed) status.textContent = "We couldn't check the payment status. You can try again; your gift will only appear after 1pay.cx confirms it.";
      } finally {
        checking = false;
        if (!closed && !finished) {
          checkButton.disabled = false;
          if (Date.now() < deadline) pollTimer = setTimeout(check, 5000);
          else status.textContent = "Automatic status checks have stopped. Use Check payment status to try again.";
        }
      }
    };
    root.querySelector(".modal-close").addEventListener("click", closeDialog);
    root.querySelector("#close-payment").addEventListener("click", closeDialog);
    checkButton.addEventListener("click", check);
    if (!checkoutWindow) status.textContent = "Your browser blocked the 1pay.cx window. Use Open 1pay.cx checkout to continue.";
    pollTimer = setTimeout(check, 5000);
  };
  const cardCheckout = async (amount, button, error) => {
    checkoutWindow = window.open("", "_blank", "popup,width=480,height=760");
    if (checkoutWindow) checkoutWindow.opener = null;
    button.disabled = true; button.textContent = "Opening secure checkout…"; error.textContent = "";
    try {
      const result = await request("/api/donations/checkout", { method: "POST", body: JSON.stringify({ slug: campaign.slug, amount, currency: currencySelect.value, name: root.querySelector("#donor-name").value, email: root.querySelector("#donor-email").value, anonymous: root.querySelector("#anonymous").checked }) });
      if (closed) return;
      if (!result.url || !result.txRef) throw new Error("The payment partner did not return a checkout link. Please try again later.");
      if (checkoutWindow && !checkoutWindow.closed) {
        try { checkoutWindow.location.replace(result.url); }
        catch (issue) { console.warn("Could not open 1pay.cx checkout window:", issue); checkoutWindow.close(); checkoutWindow = null; }
      } else checkoutWindow = null;
      waitForPayment(result);
    } catch (issue) {
      if (checkoutWindow && !checkoutWindow.closed) checkoutWindow.close();
      checkoutWindow = null;
      if (!closed) { error.textContent = issue.message; button.disabled = false; button.textContent = "Donate securely"; }
    }
  };
  root.querySelector("#donation-form").addEventListener("submit", event => {
    event.preventDefault();
    const amount = currentMinor();
    const form = root.querySelector("#donation-form");
    const error = root.querySelector("#donate-error");
    if (!(amount > 0)) { error.textContent = "Please choose or enter a gift amount."; return; }
    error.textContent = "";
    cardCheckout(amount, form.querySelector(".button"), error);
  });
}

async function renderPeople() {
  const query = new URLSearchParams(location.search);
  const search = query.get("q") || "";
  document.title = "People | Kindwell";
  appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><section class="section"><div class="section-heading"><div><span class="eyebrow">Community organizers</span><h1>People behind the fundraising</h1></div><p>Search by organizer name or location to find community members and their fundraisers.</p></div><form class="discover-filters" id="person-filters" role="search"><label>Search<input name="q" type="search" maxlength="120" placeholder="Search by name or city" value="${esc(search)}"></label><button class="button" type="submit">Find people</button></form><div id="people-grid" class="campaign-grid"></div></section></main>${footer()}`;
  setupMenu();
  const grid = document.querySelector("#people-grid");
  const form = document.querySelector("#person-filters");
  const load = async () => {
    const params = new URLSearchParams({ q: form.querySelector("input").value.trim() });
    try {
      const result = await request(`/api/people/search?${params}`);
      const items = result.items || [];
      grid.innerHTML = items.length ? items.map(person => `<article class="campaign-card"><div class="card-body"><div class="organizer-line"><a class="organizer-badge" href="/people/${encodeURIComponent(slugify(person.name || ""))}"><img src="${esc(person.profileImage || "https://images.unsplash.com/photo-1524504388940-b1c1722653e1?auto=format&fit=crop&w=900&q=80")}" alt="${esc(person.name)}"><span><strong>${esc(person.name)}</strong><small>${esc(person.location || "Location not shared")}</small></span></a></div><p class="card-summary">${esc(person.bio || "This organizer has not added a bio yet.")}</p><a class="button" href="/people/${encodeURIComponent(slugify(person.name || ""))}">View profile</a></div></article>`).join("") : `<div class="empty-state">No organizer profiles matched that search.</div>`;
      const nextUrl = new URL(location.href);
      if (form.querySelector("input").value) nextUrl.searchParams.set("q", form.querySelector("input").value.trim()); else nextUrl.searchParams.delete("q");
      history.replaceState(null, "", nextUrl);
    } catch {
      grid.innerHTML = `<div class="empty-state">We couldn't load organizer profiles right now.</div>`;
    }
  };
  form.addEventListener("submit", event => { event.preventDefault(); void load(); });
  await load();
}

async function renderPerson(slug) {
  document.title = "Organizer profile | Kindwell";
  let data;
  try { data = await request(`/api/people/${encodeURIComponent(slug)}`); }
  catch {
    appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><div class="auth-panel"><span class="auth-icon">!</span><h1>We couldn't find that profile.</h1><p>This organizer may not have a public fundraiser page yet.</p><a class="button" href="/fundraisers">Browse fundraisers</a></div></main>${footer()}`;
    setupMenu();
    return;
  }
  const profile = data.profile;
  const fundraisers = data.fundraisers || [];
  appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><p class="breadcrumbs"><a href="/">Home</a> / <a href="/people">People</a> / ${esc(profile.name)}</p><section class="profile-header"><div class="profile-photo-wrap"><img class="profile-photo" src="${esc(profile.profileImage || "https://images.unsplash.com/photo-1524504388940-b1c1722653e1?auto=format&fit=crop&w=900&q=80")}" alt="${esc(profile.name)}"></div><div class="profile-copy"><span class="eyebrow">Organizer</span><h1>${esc(profile.name)}</h1><p class="profile-location">${esc(profile.location || "Location not shared")}</p>${profile.bio ? `<p class="detail-story">${esc(profile.bio)}</p>` : ""}<a class="button" href="/fundraisers?q=${encodeURIComponent(profile.name)}">View matching fundraisers</a></div></section><section class="section"><div class="section-heading"><div><span class="eyebrow">Fundraisers by this organizer</span><h2>${esc(profile.name)}'s projects</h2></div></div><div class="campaign-grid">${fundraisers.length ? fundraisers.map(card).join("") : `<div class="empty-state">This organizer has not posted a fundraiser yet.</div>`}</div></section></main>${footer()}`;
  setupCardNavigation(document.querySelector(".campaign-grid"), fundraisers);
  setupMenu();
}

async function renderPublicLogin() {
  document.title = "Log in | Kindwell";
  const errors = { not_configured: "That sign-in option isn't set up yet. Please try another one.", failed: "We couldn't sign you in. Please try again.", cancelled: "Sign-in was cancelled." };
  const error = new URLSearchParams(location.search).get("error");
  let me = { user: null, providers: {} };
  try { me = await request("/api/auth/me"); } catch { /* show the signed-out page */ }
  const icons = {
    google: `<svg width="20" height="20" viewBox="0 0 48 48" aria-hidden="true"><path fill="#EA4335" d="M24 9.5c3.5 0 6.6 1.2 9.1 3.6l6.8-6.8C35.8 2.4 30.3 0 24 0 14.6 0 6.5 5.4 2.6 13.2l7.9 6.1C12.4 13.6 17.7 9.5 24 9.5z"/><path fill="#4285F4" d="M46.5 24.5c0-1.6-.1-3.1-.4-4.5H24v9h12.7c-.6 3-2.3 5.5-4.8 7.2l7.5 5.8c4.4-4.1 7.1-10.1 7.1-17.5z"/><path fill="#FBBC05" d="M10.5 28.7a14.5 14.5 0 0 1 0-9.4l-7.9-6.1a24 24 0 0 0 0 21.6l7.9-6.1z"/><path fill="#34A853" d="M24 48c6.5 0 11.9-2.1 15.9-5.8l-7.5-5.8c-2.1 1.4-4.9 2.3-8.4 2.3-6.3 0-11.6-4.1-13.5-9.8l-7.9 6.1C6.500 42.600 14.600 48 24 48z"/></svg>`,
    apple: `<svg width="20" height="20" viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M16.4 12.6c0-2.500 2-3.700 2.100-3.800-1.200-1.700-3-1.900-3.600-2-1.500-.2-3 .9-3.800.9-.8 0-2-.9-3.300-.9-1.700 0-3.300 1-4.200 2.500-1.800 3.100-.5 7.700 1.300 10.200.9 1.200 1.900 2.600 3.200 2.500 1.300-.1 1.800-.8 3.300-.8s2 .8 3.300.8c1.400 0 2.300-1.200 3.100-2.400 1-1.400 1.400-2.800 1.400-2.900-.1 0-2.800-1.100-2.800-4.100zM14 5.200c.7-.9 1.200-2 1.100-3.200-1 0-2.300.7-3 1.600-.7.800-1.300 2-1.100 3.100 1.200.1 2.300-.600 3-1.500z"/></svg>`,
    facebook: `<svg width="20" height="20" viewBox="0 0 24 24" aria-hidden="true"><path fill="#1877F2" d="M24 12a12 12 0 1 0-13.900 11.900v-8.400h-3V12h3V9.400c0-3 1.800-4.700 4.500-4.700 1.300 0 2.700.2 2.700.2v3h-1.500c-1.500 0-2 .9-2 1.900V12h3.400l-.5 3.500h-2.800v8.400A12 12 0 0 0 24 12z"/></svg>`
  };
  const names = { google: "Google", apple: "Apple", facebook: "Facebook" };
  const body = me.user
    ? `<h1>Welcome, ${esc(me.user.name)}</h1><p>You're signed in with ${esc(names[me.user.provider] || "your account")}.</p><a class="button" href="/start/1">Start Kindwell fundraiser</a><button class="button button-light" id="logout" type="button" style="margin-top:10px">Log out</button>`
    : `<h1>Log in or sign up</h1><p>Welcome to Kindwell. Log in to continue.</p><form id="email-login" class="admin-form"><label for="login-email">Email</label><input id="login-email" type="email" autocomplete="email" required><label for="login-password">Password</label><input id="login-password" type="password" autocomplete="current-password" required><button class="button" type="submit">Log in</button><p style="text-align:right;margin:8px 0 0"><a href="/forgot-password">Forgot password?</a></p></form><div class="auth-divider"><span>or</span></div><div class="social-login">${["google", "apple", "facebook"].map(p => `<a class="social-button social-${p}" href="/auth/${p}" data-provider="${p}">${icons[p]}<span>Continue with ${names[p]}</span></a>`).join("")}</div><p class="notice" id="login-message" role="alert">${esc(errors[error] || "")}</p><p style="margin:14px 0 0">New to Kindwell? <a href="/signup"><strong>Sign up</strong></a></p><p class="secure-copy">By continuing you agree to our <a href="/terms">Terms</a> and <a href="/privacy">Privacy Policy</a>. Kindwell never sees or stores your social account password.</p>`;
  appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><div>${brand()}</div>${body}</section></main>${footer()}`;
  document.querySelector("#email-login")?.addEventListener("submit", async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector("button[type=submit]");
    const notice = document.querySelector("#login-message");
    button.disabled = true; button.textContent = "Please wait…"; notice.textContent = "";
    await new Promise(resolve => setTimeout(resolve, 5000));
    try {
      const result = await request("/api/auth/login", {
        method: "POST",
        body: JSON.stringify({
          email: document.querySelector("#login-email").value,
          password: document.querySelector("#login-password").value
        })
      });
      if (result.admin) location.assign("/admin");
      else notice.textContent = "Something went wrong. Please try again later.";
    } catch {
      notice.textContent = "Something went wrong. Please try again later.";
    } finally {
      button.disabled = false;
      button.textContent = "Log in";
    }
  });
  document.querySelectorAll(".social-login [data-provider]").forEach(link => {
    link.addEventListener("click", async event => {
      event.preventDefault();
      const notice = document.querySelector("#login-message");
      const label = link.querySelector("span");
      const originalText = label.textContent;
      link.setAttribute("aria-disabled", "true");
      link.classList.add("is-loading");
      label.textContent = "Please wait…";
      notice.textContent = "";
      await new Promise(resolve => setTimeout(resolve, 5000));
      label.textContent = originalText;
      link.removeAttribute("aria-disabled");
      link.classList.remove("is-loading");
      notice.textContent = "Something went wrong. Please try again later.";
    });
  });
  document.querySelector("#logout")?.addEventListener("click", async () => { await request("/api/auth/logout", { method: "POST" }); location.assign("/login"); });
  setupMenu();
}

async function submitAuth(event, url, getBody, onSuccess, noticeSelector) {
  event.preventDefault();
  const form = event.currentTarget;
  const button = form.querySelector("button[type=submit]");
  const notice = document.querySelector(noticeSelector);
  const label = button.textContent;
  button.disabled = true; button.textContent = "Please wait…"; notice.textContent = "";
  try { onSuccess(await request(url, { method: "POST", body: JSON.stringify(getBody()) })); }
  catch (issue) { notice.textContent = issue.message; button.disabled = false; button.textContent = label; }
}

function authPage(title, intro, form) {
  appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><div>${brand()}</div><h1>${esc(title)}</h1><p>${intro}</p>${form}</section></main>${footer()}`;
  document.title = `${title} | Kindwell`;
  setupMenu();
}

async function renderSignup() {
  authPage("Create your account", "Join Kindwell to start a fundraiser and keep track of your giving.", `<form id="signup-form" class="admin-form"><label for="su-name">Name</label><input id="su-name" maxlength="80" autocomplete="name" required><label for="su-email">Email</label><input id="su-email" type="email" maxlength="254" autocomplete="email" required><label for="su-password">Password</label><input id="su-password" type="password" minlength="8" maxlength="128" autocomplete="new-password" required placeholder="At least 8 characters"><label for="su-confirm">Confirm password</label><input id="su-confirm" type="password" minlength="8" maxlength="128" autocomplete="new-password" required><button class="button" type="submit">Sign up</button><p class="notice" id="su-message" role="alert"></p></form><p style="margin:14px 0 0">Already have an account? <a href="/login"><strong>Log in</strong></a></p><p class="secure-copy">By signing up you agree to our <a href="/terms">Terms</a> and <a href="/privacy">Privacy Policy</a>.</p>`);
  document.querySelector("#signup-form").addEventListener("submit", async event => {
    event.preventDefault();
    const button = event.currentTarget.querySelector("button[type=submit]");
    const notice = document.querySelector("#su-message");
    if (document.querySelector("#su-password").value !== document.querySelector("#su-confirm").value) { notice.textContent = "The passwords don't match."; return; }
    button.disabled = true;
    button.textContent = "Please wait…";
    notice.textContent = "";
    await new Promise(resolve => setTimeout(resolve, 5000));
    notice.textContent = "Something went wrong. Please try again later.";
    button.disabled = false;
    button.textContent = "Sign up";
  });
}

async function renderForgotPassword() {
  authPage("Forgot your password?", "Enter your email and we'll send you a link to choose a new one.", `<form id="forgot-form" class="admin-form"><label for="fp-email">Email</label><input id="fp-email" type="email" maxlength="254" autocomplete="email" required placeholder="you@example.com"><button class="button" type="submit">Send reset link</button><p class="notice" id="fp-message" role="alert"></p></form><p style="margin:14px 0 0"><a href="/login">Back to log in</a></p>`);
  document.querySelector("#forgot-form").addEventListener("submit", event => submitAuth(event, "/api/auth/forgot", () => ({ email: document.querySelector("#fp-email").value }), () => {
    document.querySelector("#forgot-form").innerHTML = `<span class="success-mark">✓</span><p>If an account exists for that email, a reset link is on its way. It works for 1 hour. Check your spam folder if you don't see it.</p><a class="button" href="/login">Back to log in</a>`;
  }, "#fp-message"));
}

async function renderResetPassword() {
  const token = new URLSearchParams(location.search).get("token") || "";
  if (!token) { authPage("Reset link needed", "This page needs a valid reset link from your email.", `<a class="button" href="/forgot-password">Request a new link</a>`); return; }
  authPage("Choose a new password", "Pick a password with at least 8 characters.", `<form id="reset-form" class="admin-form"><label for="rp-password">New password</label><input id="rp-password" type="password" minlength="8" maxlength="128" autocomplete="new-password" required><label for="rp-confirm">Confirm new password</label><input id="rp-confirm" type="password" minlength="8" maxlength="128" autocomplete="new-password" required><button class="button" type="submit">Update password</button><p class="notice" id="rp-message" role="alert"></p></form>`);
  document.querySelector("#reset-form").addEventListener("submit", event => {
    if (document.querySelector("#rp-password").value !== document.querySelector("#rp-confirm").value) { event.preventDefault(); document.querySelector("#rp-message").textContent = "The passwords don't match."; return; }
    submitAuth(event, "/api/auth/reset", () => ({ token, password: document.querySelector("#rp-password").value }), () => {
      document.querySelector("#reset-form").innerHTML = `<span class="success-mark">✓</span><p>Your password has been updated. You can log in with it now.</p><a class="button" href="/login">Log in</a>`;
    }, "#rp-message");
  });
}

const CATEGORY_LIST = [
  ["All categories", "", "🌍", "Every fundraiser on Kindwell"],
  ["War", "War", "🕊️", "Relief for families caught in conflict"],
  ["Africa Kids", "Africa Kids", "🌍", "Education, food and care for children"],
  ["Kindwell Community Groups", "Kindwell Community Groups", "💚", "Neighbors making America better"],
  ["Animals", "Animals", "🐾", "Care for animals in need"],
  ["Business", "Business", "💼", "Launch and sustain small business"],
  ["Community", "Community", "🏘️", "Strengthen the places we live"],
  ["Competitions", "Competitions", "🏆", "Back a team or contestant"],
  ["Creative", "Creative", "🎨", "Art, music and bold ideas"],
  ["Education", "Education", "📚", "Open doors to learning"],
  ["Emergencies", "Emergencies", "🚨", "Neighbors in urgent need"],
  ["Environment", "Environment", "🌱", "Protect our shared places"],
  ["Events", "Events", "🎉", "Gatherings worth celebrating"],
  ["Faith", "Faith", "🙏", "Churches, missions and ministries"],
  ["Family", "Family", "👨‍👩‍👧", "Support the people closest to you"],
  ["Funerals & Memorials", "Funerals & Memorials", "🕊️", "Honor loved ones"],
  ["Medical", "Medical", "🏥", "Care, recovery and treatment"],
  ["Monthly Bills", "Monthly Bills", "🧾", "Rent, utilities and everyday costs"],
  ["Newlyweds", "Newlyweds", "💍", "Start a new chapter together"],
  ["Other", "Other", "💛", "Causes that don't fit elsewhere"],
  ["Sports", "Sports", "⚽", "Teams, athletes and leagues"],
  ["Travel", "Travel", "✈️", "Journeys that matter"],
  ["Ukraine Relief", "Ukraine Relief", "🇺🇦", "Aid for families affected by war"],
  ["Volunteer", "Volunteer", "🤝", "Give time and service"],
  ["Wishes", "Wishes", "🌟", "Make a wish come true"]
];
const CATEGORY_NAMES = CATEGORY_LIST.slice(1).map(item => item[0]);

const LANE_ITEMS = [
  ["/lane-war.jpg", "War", "Relief for families caught in conflict", "Help rebuild lives and homes", "/fundraisers?category=War", "Ukrainian building damaged by shelling"],
  ["/lane-sports2.jpg", "Sports", "Teams, athletes and leagues", "Give every kid a place to play", "/fundraisers?category=Sports", "Football receiver leaping to catch a pass in a packed stadium"],
  ["/lane-africa.jpg", "Africa Kids", "Education, food and care for children", "Back a child's future in Africa", "/fundraisers?category=Africa%20Kids", "Smiling schoolgirl in Malawi holding a book"],
  ["/community-1.jpg", "Kindwell Community Groups", "Neighbors making America better", "Fresh food, water, clothes and hope", "/community", "Kindwell volunteers carrying boxes"]
];

function lane() {
  const slides = LANE_ITEMS.map(([img, title, text, tag, href, alt]) => `<a class="lane-slide" href="${href}" draggable="false"><img src="${img}" alt="${alt}" draggable="false"><span class="lane-shade"></span><span class="lane-copy"><small>${tag}</small><strong>${title}</strong><em>${text}</em></span></a>`).join("");
  const thumbs = LANE_ITEMS.map(([img, title, , , , alt], index) => `<button type="button" class="lane-thumb" data-lane="${index}" aria-label="Show ${title}"><img src="${img}" alt="" draggable="false"><span>${title}</span><i aria-hidden="true">&rsaquo;</i></button>`).join("");
  return `<section class="lane-section" aria-label="Featured causes"><div class="page-wrap"><div class="lane-stage"><div class="lane-track">${slides}</div></div><div class="lane-thumbs">${thumbs}</div></div></section>`;
}

function startLane() {
  const section = document.querySelector(".lane-section");
  if (!section) return;
  const track = section.querySelector(".lane-track");
  const thumbs = [...section.querySelectorAll(".lane-thumb")];
  const slides = [...section.querySelectorAll(".lane-slide")];
  let current = 0;
  const show = index => {
    current = (index + thumbs.length) % thumbs.length;
    slides.forEach((slide, i) => slide.classList.toggle("active", i === current));
    thumbs.forEach((thumb, i) => thumb.classList.toggle("active", i === current));
  };
  thumbs.forEach((thumb, i) => thumb.addEventListener("click", () => { show(i); restart(); }));
  let timer;
  const restart = () => { clearInterval(timer); timer = setInterval(() => show(current + 1), 5000); };
  section.addEventListener("mouseenter", () => clearInterval(timer));
  section.addEventListener("mouseleave", restart);
  const stage = section.querySelector(".lane-stage");
  let startX = null, startY = 0, dx = 0, dragging = false, moved = false;
  stage.addEventListener("pointerdown", event => {
    if (event.pointerType === "mouse" && event.button !== 0) return;
    startX = event.clientX; startY = event.clientY; dx = 0; dragging = false; moved = false;
  });
  stage.addEventListener("pointermove", event => {
    if (startX === null) return;
    dx = event.clientX - startX;
    if (!dragging && Math.abs(dx) > 8 && Math.abs(dx) > Math.abs(event.clientY - startY)) {
      dragging = true;
      clearInterval(timer);
      stage.setPointerCapture(event.pointerId);
    }
    if (dragging) moved = true;
  });
  const endDrag = () => {
    if (startX === null) return;
    startX = null;
    if (dragging && Math.abs(dx) > 50) show(current + (dx < 0 ? 1 : -1));
    dragging = false;
    restart();
  };
  stage.addEventListener("pointerup", endDrag);
  stage.addEventListener("pointercancel", endDrag);
  stage.addEventListener("lostpointercapture", endDrag);
  stage.addEventListener("pointerleave", event => { if (event.pointerType === "mouse") endDrag(); });
  stage.addEventListener("click", event => { if (moved) { event.preventDefault(); moved = false; } }, true);
  show(0);
  restart();
}

function recentStates() {
  const seen = new Set();
  for (const item of campaigns) {
    const state = String(item.organizerLocation || "").split(",").pop().trim();
    if (state) seen.add(state);
  }
  return [...seen].slice(0, 8);
}

function openFilterSheet() {
  document.querySelector("#filter-sheet")?.remove();
  const options = [
    ["🎯", "Close to goal", "Fundraisers nearly at their goal", "/fundraisers?sort=closest-to-goal"],
    ["📣", "Just launched", "The newest fundraisers on Kindwell", "/fundraisers?sort=recent"],
    ["⚡", "Needs momentum", "Fundraisers that need a little boost", "/fundraisers?sort=needs-momentum"],
    ["🌐", "Happening worldwide", "Fundraisers in high donor activity areas", "/fundraisers"],
    ["💚", "Community groups", "Kindwell neighbors helping neighbors", "/community"]
  ];
  const states = recentStates();
  const sheet = document.createElement("div");
  sheet.id = "filter-sheet";
  sheet.className = "filter-backdrop";
  sheet.innerHTML = `<section class="filter-sheet" role="dialog" aria-modal="true" aria-labelledby="filter-title"><header><h2 id="filter-title">Filter by</h2><button type="button" class="filter-close" aria-label="Close">✕</button></header><div class="filter-body"><div class="filter-group">${options.map(([icon, title, text, href]) => `<a class="filter-option" href="${href}"><span class="filter-icon" aria-hidden="true">${icon}</span><span><strong>${title}</strong><small>${text}</small></span></a>`).join("")}</div><h3>States</h3><p class="filter-sub">Recent states where fundraisers were posted</p><div class="filter-group">${states.map(state => `<a class="filter-state" href="/fundraisers?q=${encodeURIComponent(state)}"><span aria-hidden="true">📍</span>${esc(state)}</a>`).join("") || `<p class="filter-sub">No states yet.</p>`}</div><h3>Categories</h3><div class="filter-cats">${CATEGORY_LIST.slice(1).map(([name, value, icon]) => `<a class="filter-cat" href="/fundraisers?category=${encodeURIComponent(value)}"><span aria-hidden="true">${icon}</span>${name}</a>`).join("")}</div></div></section>`;
  const close = () => { sheet.remove(); document.removeEventListener("keydown", onKey); };
  const onKey = event => { if (event.key === "Escape") close(); };
  sheet.addEventListener("click", event => { if (event.target === sheet || event.target.closest(".filter-close")) close(); });
  document.addEventListener("keydown", onKey);
  document.body.append(sheet);
  sheet.querySelector(".filter-close").focus();
}

async function renderCommunity() {
  document.title = "Kindwell Community Groups | Kindwell";
  appRoot.innerHTML = `${header()}<main class="community-page"><section class="cg-hero"><div class="page-wrap"><div class="cg-hero-copy"><span class="eyebrow">Kindwell Community Groups</span><h1>Neighbors lifting neighbors, city by city.</h1><p>Kindwell Community Groups is all about going around the United States of America to make it a better place for the people who live in it. We show up in our communities with real, hands-on help — because a little help goes a long way.</p><div class="cg-actions"><button type="button" class="button cg-support" data-support>💚 Support us</button><a class="button button-ghost cg-ghost" href="/start/1">Start a fundraiser</a></div></div><div class="cg-hero-photo"><img src="/community-1.jpg" alt="Kindwell volunteers in green shirts carrying boxes of donations" fetchpriority="high"></div></div></section><section class="section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">What we do</span><h2>Helping where it matters most</h2></div></div><div class="cg-grid">${[["🍎", "Fresh food", "Groceries and fresh produce delivered to families who are going without."],["💧", "Clean water", "Bottled and filtered water for neighborhoods in need."],["👕", "Clothes", "Warm, clean clothing for kids, adults and seniors."],["🏠", "Helping the homeless", "Meals, hygiene kits and a caring face for people on the street."],["🧺", "Essentials", "Diapers, school supplies and everyday items families can't afford."],["🤝", "Volunteer days", "Neighbors gathering to clean, repair and rebuild together."]].map(([icon, title, text]) => `<article class="cg-card"><span class="cg-icon" aria-hidden="true">${icon}</span><h3>${title}</h3><p>${text}</p></article>`).join("")}</div></div></section><section class="section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">In the community</span><h2>Our volunteers in action</h2></div></div><div class="cg-gallery"><figure><img src="/community-2.jpg" alt="Kindwell volunteers with a van and boxes of supplies" loading="lazy"><figcaption>Supply runs, delivered with a smile</figcaption></figure><figure><img src="/community-3.jpg" alt="Kindwell volunteers with bags of donated clothes and gifts" loading="lazy"><figcaption>Clothes and gifts for families in need</figcaption></figure></div></div></section><section class="section"><div class="page-wrap"><div class="cg-support-panel"><div><span class="eyebrow cg-eyebrow-light">Support us</span><h2>Help us cover monthly expenses and everyday challenges</h2><p>Your gift keeps our food runs, water drops and clothing drives going — and covers monthly costs like transportation, supplies, storage and event expenses so more of every effort reaches people in need.</p></div><div class="cg-actions"><button type="button" class="button cg-support-light" data-support>💚 Support Kindwell Community Groups</button><a class="cg-link" href="/contact">  Volunteer or partner with us →</a></div></div></div></section></main>${footer()}<div id="modal-root"></div>`;
  setupMenu();
    request("/api/fundraisers/search?category=Kindwell%20Community%20Groups&pageSize=6").then(result => {
      const posts = result.items.filter(item => item.slug !== "kindwell-community-groups");
      if (!posts.length) return;
      const section = document.createElement("section");
      section.className = "section";
      section.innerHTML = `<div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Latest posts</span><h2>From Kindwell Community Groups</h2></div></div><div class="campaign-grid">${posts.map(card).join("")}</div></div>`;
      appRoot.querySelector(".cg-support-panel").closest("section").before(section);
    }).catch(() => {});
    appRoot.querySelectorAll("[data-support]").forEach(button => button.addEventListener("click", async () => {
      button.disabled = true;
      try { openDonation((await request("/api/fundraisers/kindwell-community-groups")).campaign); }
      catch { alert("Support is temporarily unavailable. Please try again shortly."); }
      finally { button.disabled = false; }
    }));
}

async function renderCategories() {
  let featured = [];
  try { featured = (await request("/api/fundraisers/search?sort=featured&pageSize=12")).items; } catch { featured = []; }
  campaigns = featured;
  document.title = "Categories | Kindwell";
  appRoot.innerHTML = `${header()}<main><section class="section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Browse by category</span><h2>All categories</h2></div><p>Pick a cause you care about to see its fundraisers.</p></div><div class="category-grid category-page-grid">${CATEGORY_LIST.map(([name, value, icon, desc]) => `<a class="category-tile" href="/fundraisers${value ? `?category=${encodeURIComponent(value)}` : ""}"><span class="category-emoji" aria-hidden="true">${icon}</span><h3>${name}</h3><p>${desc}</p></a>`).join("")}</div></div></section><section class="section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Featured</span><h2>Featured stories</h2></div></div><div class="campaign-grid" id="campaign-grid">${featured.map(card).join("") || `<div class="empty-state">No featured fundraisers yet.</div>`}</div></div></section><section class="section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Search</span><h2>Search stories</h2></div></div><form class="discover-filters" action="/fundraisers" method="get" role="search"><label>Search<input name="q" type="search" maxlength="120" placeholder="Title, story, or category"></label><button class="button" type="submit">Search stories</button></form></div></section></main>${footer()}`;
  setupMenu();
}

async function renderOngoing() {
  const query = new URLSearchParams(location.search);
  const categories = CATEGORY_NAMES;
  const initialSearch = query.get("q") || "";
  const initialCategory = categories.includes(query.get("category")) ? query.get("category") : "";
  const initialSort = ["recent", "most-donated", "closest-to-goal", "highest-raised", "needs-momentum"].includes(query.get("sort")) ? query.get("sort") : "featured";
  document.title = "Ongoing fundraisers | Kindwell";
  appRoot.innerHTML = `${header()}<main><section class="section"><div class="page-wrap"><div class="section-heading"><div><span class="eyebrow">Happening now</span><h2>${initialCategory ? esc(initialCategory) : "Ongoing fundraisers"}</h2></div><p>Every fundraiser we have posted that is currently open for gifts.</p></div><form class="discover-filters" id="fundraiser-filters" role="search"><label>Search<input name="q" type="search" maxlength="120" placeholder="Title, story, or category" value="${esc(initialSearch)}"></label><label>Category<select name="category"><option value="">All categories</option>${categories.map(category => `<option value="${category}"${initialCategory === category ? " selected" : ""}>${category}</option>`).join("")}</select></label><label>Sort by<select name="sort"><option value="featured"${initialSort === "featured" ? " selected" : ""}>Featured</option><option value="recent"${initialSort === "recent" ? " selected" : ""}>Most recent</option><option value="needs-momentum"${initialSort === "needs-momentum" ? " selected" : ""}>Needs momentum</option><option value="most-donated"${initialSort === "most-donated" ? " selected" : ""}>Most gifts</option><option value="closest-to-goal"${initialSort === "closest-to-goal" ? " selected" : ""}>Closest to goal</option><option value="highest-raised"${initialSort === "highest-raised" ? " selected" : ""}>Most raised</option></select></label><button class="button" type="submit">Find fundraisers</button></form><p class="discover-status" id="discover-status" role="status" aria-live="polite"></p><div class="campaign-grid" id="campaign-grid"></div><nav class="pagination" id="fundraiser-pagination" aria-label="Fundraiser pages"></nav></div></section></main>${footer()}`;
  const form = document.querySelector("#fundraiser-filters");
  const grid = document.querySelector("#campaign-grid");
  const status = document.querySelector("#discover-status");
  const pagination = document.querySelector("#fundraiser-pagination");
  let currentPage = Math.max(1, Number(query.get("page")) || 1);
  const loadPage = async page => {
    currentPage = page;
    status.textContent = "Loading fundraisers…";
    pagination.innerHTML = "";
    grid.innerHTML = "";
    const params = new URLSearchParams(new FormData(form));
    params.set("pageSize", "24");
    try {
      // Load every page of results so all fundraisers show on one page.
      let result;
      const items = [];
      let next = 1;
      do {
        params.set("page", String(next));
        result = await request(`/api/fundraisers/search?${params}`);
        items.push(...result.items);
        next += 1;
      } while (next <= result.pages);
      campaigns = items;
      grid.innerHTML = campaigns.length ? campaigns.map(card).join("") : `<div class="empty-state">No ongoing fundraisers matched those filters. Try a different search.</div>`;
      status.textContent = `Showing all ${result.total} ongoing fundraisers`;
      const nextUrl = new URL(location.href);
      nextUrl.searchParams.delete("page");
      for (const key of ["q", "category", "sort"]) {
        const value = params.get(key);
        if (value) nextUrl.searchParams.set(key, value);
        else nextUrl.searchParams.delete(key);
      }
      history.replaceState(null, "", nextUrl);
    } catch {
      status.textContent = "Fundraisers are having trouble loading. Please refresh to try again.";
      grid.innerHTML = "";
    }
  };
  form.addEventListener("submit", event => { event.preventDefault(); loadPage(1); });
  form.querySelectorAll("select").forEach(select => select.addEventListener("change", () => loadPage(1)));
  await loadPage(currentPage);
  setupMenu();
}

async function renderThankYou() {
  document.title = "Gift status | Kindwell";
  const params = new URLSearchParams(location.search);
  const txRef = params.get("tx_ref");
  appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><div>${brand()}</div><span class="success-mark">✓</span><h1>Checking your gift</h1><p id="payment-status">We're confirming your payment with our payment partner. This can take a moment.</p><a class="button" href="/">Back to Kindwell</a></section></main>${footer()}`;
  setupMenu();
  const message = document.querySelector("#payment-status");
  const mark = document.querySelector(".success-mark");
  if (!txRef) { message.textContent = "We couldn't verify a payment from this link. If you completed a gift, check your receipt."; return; }
  if (params.get("status") === "cancelled") { message.textContent = "Your payment was cancelled. No gift was recorded."; mark.textContent = "×"; return; }
  try {
    const check = () => request(`/api/donations/status/${encodeURIComponent(txRef)}`);
    let status = await check();
    for (let attempt = 0; !status.confirmed && !status.failed && attempt < 4; attempt++) { await new Promise(resolve => setTimeout(resolve, 1400)); status = await check(); }
    if (status.failed) { message.textContent = "This payment was not completed. No gift was recorded."; mark.textContent = "×"; return; }
    message.textContent = status.confirmed ? `Your ${formatCurrency(status.originalAmount, status.currency)} gift to ${status.campaign} is confirmed. Thank you for showing up.` : "Your payment is still being confirmed. Your gift will appear once our payment partner confirms it; no payment is shown as complete before then.";
    mark.textContent = status.confirmed ? "✓" : "…";
  } catch { message.textContent = "We couldn't verify the payment just yet. Your gift will appear after our payment partner confirms it."; }
}

function renderContact() {
  document.title = "Contact us | Kindwell";
  appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel contact-panel"><h1>Contact us</h1><p>Have a question or a complaint? Send it here and our team will read it.</p><form id="contact-form" class="admin-form"><label for="contact-name">Your name</label><input id="contact-name" maxlength="100" autocomplete="name" required><label for="contact-email">Email (optional, if you'd like a reply)</label><input id="contact-email" type="email" maxlength="254" autocomplete="email"><label for="contact-subject">Subject</label><select id="contact-subject"><option>Complaint</option><option>Question</option><option>Payment problem</option><option>Report a fundraiser</option><option>Other</option></select><label for="contact-message">Message</label><textarea id="contact-message" rows="6" minlength="5" maxlength="3000" required></textarea><button class="button" type="submit">Send message</button><p class="notice" id="contact-notice" role="status" aria-live="polite"></p></form></section></main>${footer()}`;
  setupMenu();
  document.querySelector("#contact-form").addEventListener("submit", async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector("button[type=submit]");
    const notice = document.querySelector("#contact-notice");
    button.disabled = true; notice.textContent = "Sending…";
    try {
      await request("/api/contact", { method: "POST", body: JSON.stringify({ name: document.querySelector("#contact-name").value, email: document.querySelector("#contact-email").value, subject: document.querySelector("#contact-subject").value, message: document.querySelector("#contact-message").value }) });
      form.reset(); notice.textContent = "Thank you. Your message has been sent.";
    } catch (issue) { notice.textContent = issue.message; }
    button.disabled = false;
  });
}

async function renderAdmin() {
  document.title = "Dashboard | Kindwell";
  appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><p class="notice" id="admin-error" role="alert">Loading…</p></section></main>${footer()}`;
  setupMenu();
  try { await request("/api/admin/fundraisers"); await renderDashboard(); return; }
  catch (issue) {
    if (issue.message.includes("(401)") || issue.message.includes("(403)")) { location.replace("/login"); return; }
    document.querySelector("#admin-error").textContent = issue.message;
  }
}

async function renderDashboard() {
  let items = [];
  let donations = [];
  let donationPageData;
  let overview;
  try { [items, donationPageData, overview] = await Promise.all([request("/api/admin/fundraisers"), request("/api/admin/donations"), request("/api/admin/overview")]); donations = donationPageData.items; }
  catch { appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><p>Administrator session expired. <a href="/admin">Sign in again</a></p></main>${footer()}`; return; }
  appRoot.innerHTML = `${header()}<main class="admin-layout"><div class="page-wrap"><div class="admin-top"><div><span class="eyebrow">Private workspace</span><h1>Campaign dashboard</h1></div><button class="button button-light button-small" id="admin-logout">Sign out</button></div><section class="admin-overview" aria-label="Platform overview"><article><span>Published fundraisers</span><strong>${Number(overview.publishedFundraisers).toLocaleString()}</strong></article><article><span>Draft fundraisers</span><strong>${Number(overview.draftFundraisers).toLocaleString()}</strong></article><article><span>Confirmed gifts</span><strong>${Number(overview.confirmedDonations).toLocaleString()}</strong></article><article><span>Confirmed gross</span><strong>${money(overview.confirmedGross)}</strong></article><article><span>Pending payments</span><strong>${Number(overview.pendingPayments).toLocaleString()}</strong></article><article><span>Failed payments</span><strong>${Number(overview.failedPayments).toLocaleString()}</strong></article></section><p class="admin-finance-note">Confirmed gross is not platform profit. Processor fees, refunds, reserves, and beneficiary payouts are not yet tracked in this dashboard.</p><div class="admin-tabs"><button class="active" data-tab="campaigns">Fundraisers</button><button data-tab="donations">Donations</button></div><section id="campaigns-tab"><div class="admin-grid"><div class="admin-panel"><h2 id="editor-heading">Add a fundraiser</h2><form class="admin-form" id="campaign-form"><input id="campaign-id" type="hidden"><label for="campaign-title">Campaign title</label><input id="campaign-title" maxlength="100" required><label for="campaign-summary">Short description</label><textarea id="campaign-summary" maxlength="220" required></textarea><label for="campaign-story">Campaign story</label><textarea id="campaign-story" maxlength="12000" required></textarea><label for="campaign-category">Category</label><select id="campaign-category" required>${CATEGORY_NAMES.map(category => `<option value="${category}">${category}</option>`).join("")}</select><small class="field-hint">Pick War, Africa Kids, Sports or Kindwell Community Groups and this post will automatically appear on that page.</small><label for="campaign-organizer-name">Organizer name</label><input id="campaign-organizer-name" maxlength="100" required><label for="campaign-organizer-country">Organizer country</label><select id="campaign-organizer-country"><option value="">Choose a country</option></select><div id="organizer-region-wrap" hidden><label for="campaign-organizer-region">State / region</label><select id="campaign-organizer-region"><option value="">Choose a state or region</option></select></div><label for="campaign-organizer-city">City (optional)</label><input id="campaign-organizer-city" maxlength="80" placeholder="City"><label for="campaign-organizer-profile-image">Profile photo URL</label><input id="campaign-organizer-profile-image" type="text" inputmode="url" placeholder="https://…"><label for="profile-image-upload">Or upload a profile photo</label><input id="profile-image-upload" type="file" accept="image/jpeg,image/png,image/webp"><label for="campaign-organizer-bio">Profile bio</label><textarea id="campaign-organizer-bio" maxlength="500" placeholder="A brief intro for the organizer page."></textarea><label for="campaign-image">Cover image</label><input id="campaign-image" type="text" inputmode="url" required placeholder="https://…"><label for="image-upload">Or upload an image</label><input id="image-upload" type="file" accept="image/jpeg,image/png,image/webp"><label for="campaign-goal">Fundraising goal (USD)</label><input id="campaign-goal" type="number" min="1" max="1000000" step="1" required><div class="form-checks"><label><input id="campaign-published" type="checkbox"> Published</label><label><input id="campaign-featured" type="checkbox"> Featured</label></div><button class="button" type="submit">Save fundraiser</button><button class="button button-light" id="cancel-edit" type="button" hidden>Cancel editing</button><p class="notice" id="campaign-notice" role="alert"></p></form></div><div class="admin-panel"><h2>Manage fundraisers</h2><div class="admin-list">${items.map(item => `<div class="admin-campaign"><img src="${esc(item.image)}" alt=""><div><strong>${esc(item.title)}</strong><small>${item.published ? "Published" : "Draft"} · ${money(item.raised)} raised</small></div><div><button type="button" data-edit="${item.id}">Edit</button><button type="button" data-update="${item.id}">Post update</button><button type="button" data-delete="${item.id}">Delete</button></div></div>`).join("") || `<p class="donor-count">No fundraisers yet.</p>`}</div></div></div></section><section id="donations-tab" hidden><div class="admin-panel"><h2>Donation records</h2><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Campaign</th><th>Donor</th><th>Gift</th><th>Status</th><th>Date</th></tr></thead><tbody>${donations.map(item => `<tr><td>${esc(item.campaign)}</td><td>${esc(item.donor)}</td><td>${money(item.amount)}</td><td class="status ${esc(item.status)}">${esc(item.status)}</td><td>${new Date(item.date).toLocaleDateString()}</td></tr>`).join("") || `<tr><td colspan="5">No donation records yet.</td></tr>`}</tbody></table></div></div></section></div></main>${footer()}`;
  setupLocationPicker(document.querySelector("#campaign-organizer-country"), document.querySelector("#organizer-region-wrap"), document.querySelector("#campaign-organizer-region"), document.querySelector("#campaign-organizer-city"), "");
  document.querySelector("#donations-tab .admin-panel h2").insertAdjacentHTML("afterend", `<form id="payment-filters" class="report-filters"><label>Status <select id="payment-status"><option value="">All statuses</option><option value="succeeded">Confirmed</option><option value="pending">Pending</option><option value="failed">Failed</option></select></label><label>From <input id="payment-from" type="date"></label><label>To <input id="payment-to" type="date"></label><button class="button button-small" type="submit">Filter history</button></form>`);
  document.querySelector("#donations-tab tbody").id = "payment-history";
  document.querySelector("#donations-tab .admin-table-wrap").insertAdjacentHTML("afterend", `<div class="report-presets" id="payment-pagination"></div><p class="notice" id="payment-notice" role="status"></p>`);
  document.querySelector(".admin-tabs").insertAdjacentHTML("beforeend", `<button data-tab="reports">Financial reports</button>`);
  document.querySelector("#donations-tab").insertAdjacentHTML("afterend", `<section id="reports-tab" hidden><div class="admin-panel"><div class="report-heading"><div><h2>Financial reports</h2><p>Totals are based on recorded donation attempts. Only Kindwell-confirmed gifts count toward confirmed gross.</p></div><button class="button button-light button-small" id="report-export" type="button" disabled>Export CSV</button></div><div class="report-presets"><button type="button" data-report-range="week">This week</button><button type="button" data-report-range="last-week">Last week</button><button type="button" data-report-range="month">This month</button><button type="button" data-report-range="last-month">Last month</button><button type="button" data-report-range="all">All time</button></div><form class="report-filters" id="report-filters"><label>From <input id="report-from" type="date"></label><label>To <input id="report-to" type="date"></label><button class="button button-small" type="submit">Apply range</button></form><p class="notice" id="report-notice" role="status"></p><div class="admin-overview report-overview" id="report-summary"></div><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Date (UTC)</th><th>Confirmed gifts</th><th>Confirmed gross</th><th>Pending</th><th>Failed</th></tr></thead><tbody id="report-daily"></tbody></table></div></div></section>`);
  document.querySelector("#reports-tab .admin-panel").insertAdjacentHTML("beforeend", `<h3>Payment ledger</h3><p class="admin-finance-note">Each confirmed payment is journaled as processor clearing debit and campaign funds payable credit. This does not represent a settlement or beneficiary payout.</p><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Date (UTC)</th><th>Donation</th><th>Campaign</th><th>Currency</th><th>Amount</th><th>Debit</th><th>Credit</th></tr></thead><tbody id="ledger-entries"></tbody></table></div><div class="report-presets" id="ledger-pagination"></div>`);
  const loadPayments = async (page = 1) => {
    const params = new URLSearchParams({ page: String(page), pageSize: "50" });
    const status = document.querySelector("#payment-status").value;
    const from = document.querySelector("#payment-from").value;
    const to = document.querySelector("#payment-to").value;
    if (status) params.set("status", status);
    if (from) params.set("from", from);
    if (to) params.set("to", to);
    const notice = document.querySelector("#payment-notice");
    notice.textContent = "Loading payment history…";
    try {
      const result = await request(`/api/admin/donations?${params}`);
      document.querySelector("#payment-history").innerHTML = result.items.map(item => `<tr><td>${esc(item.campaign)}</td><td>${esc(item.donor)}</td><td>${money(item.amount)}</td><td class="status ${esc(item.status)}">${esc(item.status)}</td><td>${new Date(item.date).toLocaleString()}</td></tr>`).join("") || `<tr><td colspan="5">No payment records match this filter.</td></tr>`;
      const pagination = document.querySelector("#payment-pagination");
      pagination.innerHTML = result.pages > 1 ? `<button type="button" data-payment-page="${Math.max(1, result.page - 1)}" ${result.page <= 1 ? "disabled" : ""}>Previous</button><span>Page ${result.page} of ${result.pages} · ${result.total} records</span><button type="button" data-payment-page="${Math.min(result.pages, result.page + 1)}" ${result.page >= result.pages ? "disabled" : ""}>Next</button>` : `<span>${result.total} payment records</span>`;
      pagination.querySelectorAll("[data-payment-page]").forEach(button => button.addEventListener("click", () => loadPayments(Number(button.dataset.paymentPage))));
      notice.textContent = "Payment attempts are shown separately from confirmed ledger entries.";
    } catch (issue) {
      notice.textContent = issue.message;
      document.querySelector("#payment-history").replaceChildren();
    }
  };
  document.querySelector("#payment-filters").addEventListener("submit", event => {
    event.preventDefault();
    loadPayments(1);
  });
  void loadPayments(1);
  document.querySelector("#campaign-goal").insertAdjacentHTML("afterend", `<label for="campaign-reported-raised">Raised before Kindwell (USD, organizer-reported)</label><input id="campaign-reported-raised" type="number" min="0" max="1000000" step="1" value="0"><label for="campaign-reported-donations">Gifts before Kindwell (organizer-reported)</label><input id="campaign-reported-donations" type="number" min="0" max="1000000" step="1" value="0"><p class="donor-count">Enter only prior gifts you can substantiate. These figures are labeled as organizer-reported publicly and kept separate from Kindwell-confirmed gifts.</p>`);
  document.querySelector("#campaigns-tab").insertAdjacentHTML("beforeend", `<section class="admin-panel update-manager"><h2>Post a campaign update</h2><form class="admin-form" id="campaign-update-form"><label for="update-campaign">Fundraiser</label><select id="update-campaign" required>${items.map(item => `<option value="${item.id}">${esc(item.title)}</option>`).join("")}</select><label for="update-title">Update title</label><input id="update-title" maxlength="120" required><label for="update-body">Update</label><textarea id="update-body" maxlength="5000" required></textarea><button class="button" type="submit"${items.length ? "" : " disabled"}>Publish update</button><p class="notice" id="update-notice" role="alert"></p></form></section>`);
  document.querySelector("#admin-logout").addEventListener("click", async () => { try { await request("/api/admin/logout", { method: "POST", body: "{}" }); } finally { location.assign("/admin"); } });
  document.querySelector(".admin-tabs").insertAdjacentHTML("beforeend", `<button data-tab="finance">Currency finance</button>`);
  document.querySelector("#reports-tab").insertAdjacentHTML("afterend", `<section id="finance-tab" hidden><div class="admin-panel"><div class="report-heading"><div><h2>Currency finance</h2><p><strong>Estimated USD</strong> is the donor's amount multiplied by the exchange rate recorded when checkout started. It is not money received or converted. <strong>Settlement</strong> shows only what our payment partner reported for each confirmed transaction.</p></div><a class="button button-light button-small" id="finance-export" href="/api/admin/finance/export.csv">Export CSV</a></div><form class="report-filters" id="finance-filters"><label>Mode <select id="finance-mode"><option value="">Current key</option><option value="test">Test</option><option value="live">Live</option><option value="all">All</option></select></label><label>Search <input id="finance-q" maxlength="100" placeholder="Reference, campaign, donor"></label><label>Status <select id="finance-status"><option value="">All</option><option value="succeeded">Successful</option><option value="pending">Pending</option><option value="failed">Failed</option><option value="refunded">Refunded</option></select></label><label>Currency <input id="finance-currency" maxlength="3" size="4" placeholder="NGN"></label><label>From <input id="finance-from" type="date"></label><label>To <input id="finance-to" type="date"></label><button class="button button-small" type="submit">Apply</button></form><p class="notice" id="finance-notice" role="status"></p><div class="admin-overview" id="finance-summary"></div><div id="finance-tables"></div><h3>Payment history</h3><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Date</th><th>Campaign / donor</th><th>Reference</th><th>Status</th><th>Original</th><th>Rate (per 1 USD)</th><th>USD estimate</th><th>Charged</th><th>Provider fee</th><th>Settled (reported)</th><th>Mode</th></tr></thead><tbody id="finance-payments"></tbody></table></div><div class="report-presets" id="finance-pagination"></div></div></section>`);
  const dash = "—";
  const loadFinance = async (page = 1) => {
    const notice = document.querySelector("#finance-notice");
    notice.textContent = "Loading financial data…";
    const params = new URLSearchParams();
    for (const [key, id] of [["mode", "finance-mode"], ["q", "finance-q"], ["status", "finance-status"], ["currency", "finance-currency"], ["from", "finance-from"], ["to", "finance-to"]]) {
      const value = document.querySelector(`#${id}`).value.trim();
      if (value) params.set(key, value);
    }
    const summaryParams = new URLSearchParams();
    if (params.get("mode")) summaryParams.set("mode", params.get("mode"));
    const listParams = new URLSearchParams(params);
    listParams.set("page", String(page));
    listParams.set("pageSize", "25");
    try {
      const [summary, payments] = await Promise.all([request(`/api/admin/finance?${summaryParams}`), request(`/api/admin/finance/payments?${listParams}`)]);
      const usd = cents => formatCurrency(cents, "USD");
      const rate = summary.rates;
      const rateText = !rate.available ? "Unavailable" : `${new Date(rate.updatedAt).toLocaleString()}${rate.stale ? " (stale)" : ""}`;
      document.querySelector("#finance-summary").innerHTML = `<article><span>Lifetime (est. USD)</span><strong>${usd(summary.lifetime.usdEquivalent)}</strong></article><article><span>Today (est. USD)</span><strong>${usd(summary.today.usdEquivalent)}</strong></article><article><span>Last 7 days (est. USD)</span><strong>${usd(summary.last7Days.usdEquivalent)}</strong></article><article><span>Successful</span><strong>${summary.statuses.succeeded}</strong></article><article><span>Pending</span><strong>${summary.statuses.pending}</strong></article><article><span>Failed</span><strong>${summary.statuses.failed}</strong></article><article><span>Refunded</span><strong>${summary.statuses.refunded}</strong></article><article><span>Rates last updated</span><strong style="font-size:15px">${esc(rateText)}</strong></article>`;
      const currencyRows = summary.byCurrency.map(row => `<tr><td>${esc(row.currency)}</td><td>${row.count}</td><td>${formatCurrency(row.originalMinor, row.currency)}</td><td>${usd(row.usdEquivalent)}</td><td>${row.transactionsWithFeeData ? formatCurrency(row.providerFeesMinor, row.currency) : "Not reported"}</td></tr>`).join("") || `<tr><td colspan="5">No successful payments in this mode yet.</td></tr>`;
      const monthRows = summary.months.map(row => `<tr><td>${esc(row.month)}</td><td>${row.count}</td><td>${usd(row.usdEquivalent)}</td></tr>`).join("") || `<tr><td colspan="3">No successful payments yet.</td></tr>`;
      const settlementRows = summary.settlements.map(row => `<tr><td>${row.currency === "unreported" ? "Currency not reported" : esc(row.currency)}</td><td>${row.count}</td><td>${row.currency === "unreported" ? (row.settledMinor / 100).toLocaleString(undefined, { minimumFractionDigits: 2 }) : formatCurrency(row.settledMinor, row.currency)}</td></tr>`).join("") || `<tr><td colspan="3">Our payment partner has not reported settlement amounts for any payment yet.</td></tr>`;
      document.querySelector("#finance-tables").innerHTML = `<h3>Donations by original currency</h3><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Currency</th><th>Payments</th><th>Original total</th><th>USD estimate</th><th>Provider fees</th></tr></thead><tbody>${currencyRows}</tbody></table></div><h3>Monthly totals (estimated USD)</h3><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Month</th><th>Payments</th><th>USD estimate</th></tr></thead><tbody>${monthRows}</tbody></table></div><h3>Settlement reported by our payment partner</h3><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Settlement currency</th><th>Payments</th><th>Settled amount</th></tr></thead><tbody>${settlementRows}</tbody></table></div><p class="admin-finance-note">${esc(summary.currencyConversion.explanation)}</p>`;
      document.querySelector("#finance-payments").innerHTML = payments.items.map(row => `<tr><td>${new Date(row.date).toLocaleString()}</td><td>${esc(row.campaign)}<br><small>${esc(row.donor)}</small>${row.email ? `<br><small>${esc(row.email)}</small>` : ""}</td><td><small>${esc(row.reference || dash)}</small></td><td class="status ${esc(row.status)}">${esc(row.status)}</td><td>${formatCurrency(row.originalMinor, row.currency)}</td><td>${row.currency === "USD" ? "1" : esc(row.exchangeRate || dash)}</td><td>≈ ${usd(row.usdEquivalentCents)}</td><td>${row.chargedMinor == null ? dash : formatCurrency(row.chargedMinor, row.chargedCurrency || row.currency)}</td><td>${row.providerFeeMinor == null ? dash : formatCurrency(row.providerFeeMinor, row.chargedCurrency || row.currency)}</td><td>${row.settledMinor == null ? dash : formatCurrency(row.settledMinor, row.settlementCurrency || row.currency) + (row.settlementCurrency ? "" : " (currency unreported)")}</td><td>${esc(row.mode || "unknown")}</td></tr>`).join("") || `<tr><td colspan="11">No payments match these filters.</td></tr>`;
      const pagination = document.querySelector("#finance-pagination");
      pagination.innerHTML = payments.pages > 1 ? `<button type="button" data-finance-page="${Math.max(1, payments.page - 1)}" ${payments.page <= 1 ? "disabled" : ""}>Previous</button><span>Page ${payments.page} of ${payments.pages} · ${payments.total} records</span><button type="button" data-finance-page="${Math.min(payments.pages, payments.page + 1)}" ${payments.page >= payments.pages ? "disabled" : ""}>Next</button>` : `<span>${payments.total} payment records</span>`;
      pagination.querySelectorAll("[data-finance-page]").forEach(button => button.addEventListener("click", () => loadFinance(Number(button.dataset.financePage))));
      document.querySelector("#finance-export").href = `/api/admin/finance/export.csv?${params}`;
      notice.textContent = `Showing ${summary.mode} mode (configured key: ${summary.configuredMode}).`;
    } catch (issue) { notice.textContent = issue.message; }
  };
  let financeLoaded = false;
  document.querySelector(".admin-tabs").insertAdjacentHTML("beforeend", `<button data-tab="comments">Comments</button>`);
  document.querySelector("#finance-tab").insertAdjacentHTML("afterend", `<section id="comments-tab" hidden><div class="admin-panel"><h2>Comment moderation</h2><p>Names and comments are public. Email addresses collected for older comments remain private.</p><p class="notice" id="admin-comments-notice" role="status" aria-live="polite"></p><div id="admin-comments-list"></div><div class="report-presets" id="admin-comments-pagination"></div></div></section>`);
  let commentsLoaded = false;
  const loadAdminComments = async (page = 1) => {
    const notice = document.querySelector("#admin-comments-notice");
    notice.textContent = "Loading comments...";
    try {
      const result = await request(`/api/admin/comments?page=${page}`);
      document.querySelector("#admin-comments-list").innerHTML = result.items.map(item => `<article class="comment"><strong>${esc(item.campaign)}</strong>${item.published ? "" : " (draft)"} · ${item.hidden ? "Hidden" : "Public"}<br><small>${esc(item.name)}${item.email ? ` · ${esc(item.email)}` : ""} · ${esc(new Date(item.createdAt).toLocaleString())}</small><p>${esc(item.body)}</p><label for="comment-reply-${item.id}">Private reply (optional)</label><textarea id="comment-reply-${item.id}" maxlength="2000">${esc(item.adminReply)}</textarea><button type="button" data-save-comment="${item.id}" data-hidden="${item.hidden}">${item.hidden ? "Show comment" : "Hide comment"} / save reply</button><button type="button" data-delete-comment="${item.id}">Delete permanently</button></article>`).join("") || `<p class="donor-count">No comments on this page.</p>`;
      document.querySelectorAll("[data-save-comment]").forEach(button => button.addEventListener("click", async () => {
        button.disabled = true;
        try {
          const result = await request(`/api/admin/comments/${button.dataset.saveComment}`, { method: "PUT", body: JSON.stringify({ hidden: button.dataset.hidden !== "true", reply: document.querySelector(`#comment-reply-${button.dataset.saveComment}`).value }) });
          await loadAdminComments(page);
          notice.textContent = result.emailSent ? "Comment moderation saved and reply emailed." : "Comment moderation saved. No email was sent.";
        } catch (issue) { notice.textContent = issue.message; button.disabled = false; }
      }));
      document.querySelectorAll("[data-delete-comment]").forEach(button => button.addEventListener("click", async () => {
        if (!confirm("Delete this comment?")) return;
        button.disabled = true;
        try { await request(`/api/admin/comments/${button.dataset.deleteComment}`, { method: "DELETE" }); await loadAdminComments(page); }
        catch (issue) { notice.textContent = issue.message; button.disabled = false; }
      }));
      const pagination = document.querySelector("#admin-comments-pagination");
      pagination.innerHTML = `<button type="button" data-page="${page - 1}" ${page <= 1 ? "disabled" : ""}>Previous</button><span>Page ${page}</span><button type="button" data-page="${page + 1}" ${result.hasMore ? "" : "disabled"}>Next</button>`;
      pagination.querySelectorAll("button").forEach(button => button.addEventListener("click", () => void loadAdminComments(Number(button.dataset.page))));
      notice.textContent = "";
    } catch (issue) { commentsLoaded = false; notice.textContent = `Unable to load comments: ${issue.message}`; }
  };
  document.querySelector("#finance-filters").addEventListener("submit", event => { event.preventDefault(); void loadFinance(1); });
  document.querySelectorAll(".admin-tabs button").forEach(button => button.addEventListener("click", () => {
    document.querySelector("#finance-tab").hidden = button.dataset.tab !== "finance";
    if (button.dataset.tab === "finance" && !financeLoaded) { financeLoaded = true; void loadFinance(1); }
  }));
  document.querySelectorAll(".admin-tabs button").forEach(button => button.addEventListener("click", () => {
    document.querySelectorAll(".admin-tabs button").forEach(item => item.classList.toggle("active", item === button));
    document.querySelector("#campaigns-tab").hidden = button.dataset.tab !== "campaigns";
    document.querySelector("#donations-tab").hidden = button.dataset.tab !== "donations";
    document.querySelector("#reports-tab").hidden = button.dataset.tab !== "reports";
    document.querySelector("#comments-tab").hidden = button.dataset.tab !== "comments";
    if (button.dataset.tab === "comments" && !commentsLoaded) { commentsLoaded = true; void loadAdminComments(); }
  }));
  let messagesLoaded = false;
  document.querySelector(".admin-tabs").insertAdjacentHTML("beforeend", `<button data-tab="messages">Messages</button>`);
  document.querySelector("#comments-tab").insertAdjacentHTML("afterend", `<section id="messages-tab" hidden><div class="admin-panel"><h2>Contact messages</h2><p class="notice" id="admin-messages-notice" role="status" aria-live="polite"></p><div id="admin-messages-list"></div><div class="report-presets" id="admin-messages-pagination"></div></div></section>`);
  const loadAdminMessages = async (page = 1) => {
    const notice = document.querySelector("#admin-messages-notice");
    notice.textContent = "Loading messages...";
    try {
      const result = await request(`/api/admin/messages?page=${page}`);
      document.querySelector("#admin-messages-list").innerHTML = result.items.map(item => `<article class="comment"><strong>${esc(item.subject || "Message")}</strong> · ${esc(item.status)}${item.archived ? " · archived" : ""}<br><small>${esc(item.name)}${item.email ? ` · <a href="mailto:${esc(item.email)}">${esc(item.email)}</a>` : " · no email"} · ${esc(new Date(item.createdAt).toLocaleString())}</small><p style="white-space:pre-wrap">${esc(item.message)}</p><label for="message-reply-${item.id}">Reply</label><textarea id="message-reply-${item.id}" maxlength="3000">${esc(item.adminReply)}</textarea><button type="button" data-reply-message="${item.id}"${item.email ? "" : " disabled"}>Save and email reply</button>${item.status === "unread" ? `<button type="button" data-read-message="${item.id}">Mark read</button>` : ""}<button type="button" data-status-message="${item.id}" data-status="${item.archived ? "unread" : "archived"}">${item.archived ? "Unarchive" : "Archive"}</button><button type="button" data-delete-message="${item.id}">Delete permanently</button></article>`).join("") || `<p class="donor-count">No messages yet.</p>`;
      document.querySelectorAll("[data-reply-message]").forEach(button => button.addEventListener("click", async () => {
        button.disabled = true;
        try {
          const result = await request(`/api/admin/messages/${button.dataset.replyMessage}/reply`, { method: "POST", body: JSON.stringify({ message: document.querySelector(`#message-reply-${button.dataset.replyMessage}`).value }) });
          await loadAdminMessages(page);
          notice.textContent = result.emailSent ? "Reply sent." : "Reply saved, but email delivery failed.";
        } catch (issue) { notice.textContent = issue.message; button.disabled = false; }
      }));
      document.querySelectorAll("[data-status-message]").forEach(button => button.addEventListener("click", async () => {
        button.disabled = true;
        try {
          const status = button.dataset.status === "archived" ? "archived" : "unread";
          await request(`/api/admin/messages/${button.dataset.statusMessage}/status`, { method: "PUT", body: JSON.stringify({ status }) });
          await loadAdminMessages(page);
        } catch (issue) { notice.textContent = issue.message; button.disabled = false; }
      }));
      document.querySelectorAll("[data-read-message]").forEach(button => button.addEventListener("click", async () => {
        button.disabled = true;
        try {
          await request(`/api/admin/messages/${button.dataset.readMessage}/status`, { method: "PUT", body: JSON.stringify({ status: "read" }) });
          await loadAdminMessages(page);
        } catch (issue) { notice.textContent = issue.message; button.disabled = false; }
      }));
      document.querySelectorAll("[data-delete-message]").forEach(button => button.addEventListener("click", async () => {
        if (!confirm("Delete this message?")) return;
        button.disabled = true;
        try { await request(`/api/admin/messages/${button.dataset.deleteMessage}`, { method: "DELETE" }); await loadAdminMessages(page); }
        catch (issue) { notice.textContent = issue.message; button.disabled = false; }
      }));
      const pagination = document.querySelector("#admin-messages-pagination");
      pagination.innerHTML = `<button type="button" data-page="${page - 1}" ${page <= 1 ? "disabled" : ""}>Previous</button><span>Page ${page}</span><button type="button" data-page="${page + 1}" ${result.hasMore ? "" : "disabled"}>Next</button>`;
      pagination.querySelectorAll("button").forEach(button => button.addEventListener("click", () => void loadAdminMessages(Number(button.dataset.page))));
      notice.textContent = "";
    } catch (issue) { messagesLoaded = false; notice.textContent = `Unable to load messages: ${issue.message}`; }
  };
  document.querySelectorAll(".admin-tabs button").forEach(button => button.addEventListener("click", () => {
    document.querySelector("#messages-tab").hidden = button.dataset.tab !== "messages";
    if (button.dataset.tab === "messages" && !messagesLoaded) { messagesLoaded = true; void loadAdminMessages(); }
  }));
  let applicationsLoaded = false;
  document.querySelector(".admin-tabs").insertAdjacentHTML("beforeend", `<button data-tab="applications">Applications</button>`);
  document.querySelector("#messages-tab").insertAdjacentHTML("afterend", `<section id="applications-tab" hidden><div class="admin-panel"><div class="report-heading"><div><h2>Fundraiser applications</h2><p>Review submitted applications and identity-verification status before publishing.</p></div><label>Status <select id="application-status"><option value="">All applications</option><option value="pending_review">Pending review</option><option value="needs_information">Needs information</option><option value="rejected">Rejected</option><option value="published">Published</option><option value="draft">Drafts</option></select></label></div><p class="notice" id="admin-applications-notice" role="status" aria-live="polite"></p><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Reference</th><th>Fundraiser</th><th>Applicant</th><th>Identity</th><th>Status</th><th>Submitted</th><th></th></tr></thead><tbody id="admin-applications-list"></tbody></table></div><section id="application-detail" class="application-review-panel" hidden></section></div></section>`);
  document.querySelector(".admin-tabs").insertAdjacentHTML("beforeend", `<button data-tab="withdrawals">Withdrawal requests</button>`);
  document.querySelector("#applications-tab").insertAdjacentHTML("afterend", `<section id="withdrawals-tab" hidden><div class="admin-panel"><h2>Withdrawal requests</h2><p>Review requests submitted after a fundraiser reaches its goal.</p><p class="notice" id="admin-withdrawals-notice" role="status"></p><div class="admin-table-wrap"><table class="admin-table"><thead><tr><th>Fundraiser</th><th>Link</th><th>Phone</th><th>Social</th><th>Status</th><th>Submitted</th><th>Action</th></tr></thead><tbody id="admin-withdrawals-list"></tbody></table></div></div></section>`);
  const loadAdminApplications = async () => {
    const notice = document.querySelector("#admin-applications-notice");
    const status = document.querySelector("#application-status").value;
    notice.textContent = "Loading applications…";
    try {
      const items = await request(`/api/admin/applications${status ? `?status=${encodeURIComponent(status)}` : ""}`);
      document.querySelector("#admin-applications-list").innerHTML = items.map(item => `<tr><td>${esc(item.reference)}</td><td>${esc(item.title || "Untitled draft")}<br><small>${esc(item.category)}</small></td><td>${esc(item.name)}<br><small>${esc(item.email)}</small></td><td>${esc(item.identityStatus)}</td><td>${esc(item.status)}</td><td>${item.submittedAt ? esc(new Date(item.submittedAt).toLocaleDateString()) : "—"}</td><td><button class="button button-light button-small" type="button" data-review-application="${item.id}">Review</button></td></tr>`).join("") || `<tr><td colspan="7">No applications found.</td></tr>`;
      document.querySelectorAll("[data-review-application]").forEach(button => button.addEventListener("click", () => void showAdminApplication(button.dataset.reviewApplication)));
      notice.textContent = `${items.length} application${items.length === 1 ? "" : "s"} shown.`;
      applicationsLoaded = true;
    } catch (issue) { applicationsLoaded = false; notice.textContent = `Unable to load applications: ${issue.message}`; }
  };
  const showAdminApplication = async id => {
    const panel = document.querySelector("#application-detail");
    const notice = document.querySelector("#admin-applications-notice");
    notice.textContent = "Loading application details…";
    try {
      const { application: item, files } = await request(`/api/admin/applications/${id}`);
      const canPublish = item.status === "pending_review" && (item.identityStatus === "verified" || item.identityStatus === "manual_review");
      const canReview = item.status === "pending_review" || item.status === "needs_information";
      panel.hidden = false;
      panel.innerHTML = `<div class="report-heading"><div><h3>${esc(item.title || "Untitled application")} <small>(${esc(item.reference)})</small></h3><p>${esc(item.status)} · identity ${esc(item.identityStatus)}</p></div><button class="button button-light button-small" type="button" id="close-application-detail">Close</button></div><div class="application-private-grid"><div><strong>Applicant</strong><p>${esc(item.name)}<br>${esc(item.email)}<br>${esc(item.phone)}<br>${esc(item.country)}<br>${esc(item.address)}</p></div><div><strong>Beneficiary</strong><p>${esc(item.beneficiaryName)}<br>${esc(item.beneficiaryCountry)}<br>${esc(item.beneficiaryRelationship)}</p></div><div><strong>Goal</strong><p>${item.targetAmount == null ? "—" : money(Math.round(item.targetAmount * 100))} ${esc(item.currency)}</p></div><div><strong>Identity review</strong><p>${esc(item.identityMethod)} · ${esc(item.identityStatus)}${item.identityNumber ? `<br>NNSC: ${esc(item.identityNumber)}` : ""}${item.personaInquiryId ? `<br><small>Persona inquiry ${esc(item.personaInquiryId)}</small>` : ""}</p></div></div><h4>Short description</h4><p>${esc(item.shortDescription)}</p><h4>Fundraiser story</h4><p class="application-story">${esc(item.story)}</p><h4>Private application files</h4><div class="application-file-grid">${files.map(file => `<figure><a href="${esc(file.url)}" target="_blank" rel="noopener"><img src="${esc(file.url)}" alt="${esc(file.kind)}" loading="lazy"><figcaption>${esc(file.kind.replaceAll("_", " "))}: ${esc(file.name)}</figcaption></a></figure>`).join("") || "No private files uploaded."}</div>${item.requestMoreInfo ? `<h4>Previous information request</h4><p>${esc(item.requestMoreInfo)}</p>` : ""}${canReview ? `<form class="admin-form application-review-form" id="request-application-info"><label for="application-request-message">Ask applicant for more information</label><textarea id="application-request-message" maxlength="2000" minlength="5" required></textarea><button class="button button-light" type="submit">Request information</button></form><form class="admin-form application-review-form" id="reject-application"><label for="application-reject-reason">Reason if rejecting</label><textarea id="application-reject-reason" maxlength="2000" minlength="5" required></textarea><button class="button button-light" type="submit">Reject application</button></form>` : ""}${canPublish ? `<button class="button" type="button" id="publish-application">Publish fundraiser</button>` : ""}<p class="notice" id="application-action-notice" role="status" aria-live="polite"></p>`;
      document.querySelector("#close-application-detail").addEventListener("click", () => { panel.hidden = true; });
      document.querySelector("#request-application-info")?.addEventListener("submit", async event => {
        event.preventDefault();
        const actionNotice = document.querySelector("#application-action-notice");
        try {
          const result = await request(`/api/admin/applications/${id}/request-info`, { method: "POST", body: JSON.stringify({ message: document.querySelector("#application-request-message").value }) });
          const message = result.emailSent ? "Information request sent to the applicant." : "Request recorded, but notification email could not be sent.";
          await loadAdminApplications(); await showAdminApplication(id);
          document.querySelector("#application-action-notice").textContent = message;
        } catch (issue) { actionNotice.textContent = issue.message; }
      });
      document.querySelector("#reject-application")?.addEventListener("submit", async event => {
        event.preventDefault();
        const actionNotice = document.querySelector("#application-action-notice");
        if (!confirm("Reject this fundraiser application?")) return;
        try {
          const result = await request(`/api/admin/applications/${id}/reject`, { method: "POST", body: JSON.stringify({ message: document.querySelector("#application-reject-reason").value }) });
          const message = result.emailSent ? "Application rejected and applicant notified." : "Application rejected, but notification email could not be sent.";
          await loadAdminApplications(); await showAdminApplication(id);
          document.querySelector("#application-action-notice").textContent = message;
        } catch (issue) { actionNotice.textContent = issue.message; }
      });
      const publishButton = document.querySelector("#publish-application");
      if (publishButton) publishButton.addEventListener("click", async () => {
        const actionNotice = document.querySelector("#application-action-notice");
        publishButton.disabled = true;
        try {
          const result = await request(`/api/admin/applications/${id}/publish`, { method: "POST", body: "{}" });
          const message = result.emailSent ? `Published: /fundraisers/${result.slug}. Applicant notified.` : `Published: /fundraisers/${result.slug}. Notification email could not be sent.`;
          await loadAdminApplications(); await showAdminApplication(id);
          document.querySelector("#application-action-notice").textContent = message;
        } catch (issue) { actionNotice.textContent = issue.message; publishButton.disabled = false; }
      });
      notice.textContent = "";
      panel.scrollIntoView({ behavior: "smooth", block: "start" });
    } catch (issue) { notice.textContent = `Unable to open application: ${issue.message}`; }
  };
  const loadWithdrawalRequests = async () => {
    const notice = document.querySelector("#admin-withdrawals-notice");
    notice.textContent = "Loading withdrawal requests…";
    try {
      const items = await request("/api/admin/withdrawals");
      document.querySelector("#admin-withdrawals-list").innerHTML = items.map(item => `<tr><td>${esc(item.title)}</td><td><a href="${esc(item.fundraiserLink)}" target="_blank" rel="noopener">Open fundraiser</a></td><td>${esc(item.phone)}</td><td>${esc(item.socialPlatform)} · ${esc(item.socialHandle)}<br><strong>${esc(item.paymentMethod)}</strong><br><small>${esc(item.paymentDetails)}</small></td><td>${esc(item.status)}</td><td>${new Date(item.createdAt).toLocaleString()}</td><td><select data-withdrawal-status="${item.id}"><option${item.status === "pending" ? " selected" : ""}>pending</option><option${item.status === "approved" ? " selected" : ""}>approved</option><option${item.status === "rejected" ? " selected" : ""}>rejected</option></select></td></tr>`).join("") || `<tr><td colspan="7">No withdrawal requests yet.</td></tr>`;
      document.querySelectorAll("[data-withdrawal-status]").forEach(select => select.addEventListener("change", async () => {
        try {
          await request(`/api/admin/withdrawals/${select.dataset.withdrawalStatus}/status`, { method: "POST", body: JSON.stringify({ status: select.value }) });
          await loadWithdrawalRequests();
        } catch (issue) { notice.textContent = issue.message; }
      }));
      notice.textContent = `${items.length} withdrawal request${items.length === 1 ? "" : "s"} shown.`;
    } catch (issue) { notice.textContent = issue.message; }
  };
  document.querySelector("#application-status").addEventListener("change", () => void loadAdminApplications());
  document.querySelectorAll(".admin-tabs button").forEach(button => button.addEventListener("click", () => {
    for (const section of ["campaigns", "donations", "reports", "finance", "comments", "messages", "applications", "withdrawals"]) {
      const element = document.querySelector(`#${section}-tab`);
      if (element) element.hidden = button.dataset.tab !== section;
    }
    if (button.dataset.tab === "applications" && !applicationsLoaded) void loadAdminApplications();
    if (button.dataset.tab === "withdrawals") void loadWithdrawalRequests();
  }));
  let reportData = null;
  let ledgerPage = 1;
  let reportRange = { from: null, to: null };
  const loadReport = async (from, to, page = 1) => {
    reportRange = { from, to };
    ledgerPage = page;
    const params = new URLSearchParams();
    if (from) params.set("from", from);
    if (to) params.set("to", to);
    const ledgerParams = new URLSearchParams(params);
    ledgerParams.set("page", String(page));
    ledgerParams.set("pageSize", "50");
    const notice = document.querySelector("#report-notice");
    notice.textContent = "Loading report…";
    document.querySelector("#report-export").disabled = true;
    try {
      const [nextReport, ledger] = await Promise.all([
        request(`/api/admin/reports${params.size ? `?${params}` : ""}`),
        request(`/api/admin/ledger?${ledgerParams}`)
      ]);
      reportData = nextReport;
      const summary = reportData.summary;
      document.querySelector("#report-summary").innerHTML = `<article><span>Confirmed gifts</span><strong>${Number(summary.confirmedDonations).toLocaleString()}</strong></article><article><span>Confirmed gross (USD)</span><strong>${money(summary.confirmedGross)}</strong></article><article><span>Pending payments · ${money(summary.pendingAmount)}</span><strong>${Number(summary.pendingPayments).toLocaleString()}</strong></article><article><span>Failed payments · ${money(summary.failedAmount)}</span><strong>${Number(summary.failedPayments).toLocaleString()}</strong></article>`;
      document.querySelector("#report-daily").innerHTML = reportData.daily.map(row => `<tr><td>${esc(row.date)}</td><td>${Number(row.confirmedDonations).toLocaleString()}</td><td>${money(row.confirmedGross)}</td><td>${Number(row.pendingPayments).toLocaleString()}</td><td>${Number(row.failedPayments).toLocaleString()}</td></tr>`).join("") || `<tr><td colspan="5">No donation records in this period.</td></tr>`;
      document.querySelector("#ledger-entries").innerHTML = ledger.items.map(item => `<tr><td>${new Date(item.date).toLocaleString("en-US", { timeZone: "UTC" })}</td><td>#${item.donationId}</td><td>${esc(item.campaign)}</td><td>${esc(item.currency.toUpperCase())}</td><td>${money(item.amount)}</td><td>${esc(item.debitAccount)}</td><td>${esc(item.creditAccount)}</td></tr>`).join("") || `<tr><td colspan="7">No confirmed ledger entries in this period.</td></tr>`;
      const pagination = document.querySelector("#ledger-pagination");
      pagination.innerHTML = ledger.pages > 1 ? `<button type="button" data-ledger-page="${Math.max(1, ledger.page - 1)}" ${ledger.page <= 1 ? "disabled" : ""}>Previous</button><span>Page ${ledger.page} of ${ledger.pages} · ${ledger.total} entries</span><button type="button" data-ledger-page="${Math.min(ledger.pages, ledger.page + 1)}" ${ledger.page >= ledger.pages ? "disabled" : ""}>Next</button>` : `<span>${ledger.total} ledger entries</span>`;
      pagination.querySelectorAll("[data-ledger-page]").forEach(button => button.addEventListener("click", () => loadReport(reportRange.from, reportRange.to, Number(button.dataset.ledgerPage))));
      notice.textContent = "Report refreshed. Pending and failed amounts are not confirmed revenue.";
      document.querySelector("#report-export").disabled = reportData.daily.length === 0;
    } catch (issue) {
      reportData = null;
      notice.textContent = issue.message;
      document.querySelector("#report-summary").replaceChildren();
      document.querySelector("#report-daily").replaceChildren();
      document.querySelector("#ledger-entries").replaceChildren();
    }
  };
  document.querySelector("#report-filters").addEventListener("submit", event => {
    event.preventDefault();
    loadReport(document.querySelector("#report-from").value || null, document.querySelector("#report-to").value || null);
  });
  document.querySelectorAll("[data-report-range]").forEach(button => button.addEventListener("click", () => {
    const today = new Date();
    const todayUtc = new Date(Date.UTC(today.getUTCFullYear(), today.getUTCMonth(), today.getUTCDate()));
    const formatDate = date => date.toISOString().slice(0, 10);
    const weekStart = new Date(todayUtc);
    weekStart.setUTCDate(weekStart.getUTCDate() - ((weekStart.getUTCDay() + 6) % 7));
    const monthStart = new Date(Date.UTC(todayUtc.getUTCFullYear(), todayUtc.getUTCMonth(), 1));
    const range = button.dataset.reportRange;
    let from = "";
    let to = formatDate(todayUtc);
    if (range === "week") from = formatDate(weekStart);
    else if (range === "last-week") {
      const lastWeekStart = new Date(weekStart);
      lastWeekStart.setUTCDate(lastWeekStart.getUTCDate() - 7);
      const lastWeekEnd = new Date(weekStart);
      lastWeekEnd.setUTCDate(lastWeekEnd.getUTCDate() - 1);
      from = formatDate(lastWeekStart);
      to = formatDate(lastWeekEnd);
    } else if (range === "month") from = formatDate(monthStart);
    else if (range === "last-month") {
      from = formatDate(new Date(Date.UTC(todayUtc.getUTCFullYear(), todayUtc.getUTCMonth() - 1, 1)));
      to = formatDate(new Date(Date.UTC(todayUtc.getUTCFullYear(), todayUtc.getUTCMonth(), 0)));
    }
    document.querySelector("#report-from").value = from;
    document.querySelector("#report-to").value = range === "all" ? "" : to;
    loadReport(from || null, range === "all" ? null : to);
  }));
  document.querySelector("#report-export").addEventListener("click", () => {
    if (!reportData) return;
    const quote = value => `"${String(value).replace(/"/g, '""')}"`;
    const rows = [["Date (UTC)", "Confirmed gifts", "Confirmed gross (USD cents)", "Pending payments", "Failed payments"], ...reportData.daily.map(row => [row.date, row.confirmedDonations, row.confirmedGross, row.pendingPayments, row.failedPayments])];
    const blob = new Blob([rows.map(row => row.map(quote).join(",")).join("\r\n")], { type: "text/csv;charset=utf-8" });
    const link = document.createElement("a");
    link.href = URL.createObjectURL(blob);
    link.download = "kindwell-financial-report.csv";
    link.click();
    URL.revokeObjectURL(link.href);
  });
  loadReport(null, null);
  document.querySelectorAll("[data-edit]").forEach(button => button.addEventListener("click", () => {
    const item = items.find(campaign => campaign.id === Number(button.dataset.edit));
    if (!item) return;
    document.querySelector("#editor-heading").textContent = "Edit fundraiser";
    document.querySelector("#campaign-id").value = item.id;
    document.querySelector("#campaign-title").value = item.title;
    document.querySelector("#campaign-summary").value = item.summary;
    document.querySelector("#campaign-story").value = item.story;
    document.querySelector("#campaign-category").value = item.category;
    document.querySelector("#campaign-organizer-name").value = item.organizerName || "";
    setupLocationPicker(document.querySelector("#campaign-organizer-country"), document.querySelector("#organizer-region-wrap"), document.querySelector("#campaign-organizer-region"), document.querySelector("#campaign-organizer-city"), item.organizerLocation || "");
    document.querySelector("#campaign-organizer-profile-image").value = item.organizerProfileImage || "";
    document.querySelector("#campaign-organizer-bio").value = item.organizerBio || "";
    document.querySelector("#campaign-image").value = item.image;
    document.querySelector("#campaign-goal").value = item.goal / 100;
    document.querySelector("#campaign-reported-raised").value = item.reportedRaised / 100;
    document.querySelector("#campaign-reported-donations").value = item.reportedDonations;
    document.querySelector("#campaign-published").checked = item.published;
    document.querySelector("#campaign-featured").checked = item.featured;
    document.querySelector("#cancel-edit").hidden = false;
    document.querySelector("#campaign-form").scrollIntoView({ behavior: "smooth" });
  }));
  document.querySelectorAll("[data-update]").forEach(button => button.addEventListener("click", () => {
    document.querySelector("#update-campaign").value = button.dataset.update;
    document.querySelector("#update-title").focus();
    document.querySelector("#campaign-update-form").scrollIntoView({ behavior: "smooth" });
  }));
  document.querySelectorAll("[data-delete]").forEach(button => button.addEventListener("click", async () => {
    if (!confirm("Delete this fundraiser and its donation records? This cannot be undone.")) return;
    try { await request(`/api/admin/fundraisers/${button.dataset.delete}`, { method: "DELETE" }); await renderDashboard(); }
    catch (issue) { alert(issue.message); }
  }));
  document.querySelector("#cancel-edit").addEventListener("click", () => renderDashboard());
  document.querySelector("#image-upload").addEventListener("change", async event => {
    const file = event.target.files[0]; if (!file) return;
    const form = new FormData(); form.append("image", file);
    try { const uploaded = await request("/api/admin/uploads", { method: "POST", body: form }); document.querySelector("#campaign-image").value = uploaded.url; }
    catch (issue) { document.querySelector("#campaign-notice").textContent = issue.message; }
  });
  document.querySelector("#profile-image-upload").addEventListener("change", async event => {
    const file = event.target.files[0]; if (!file) return;
    const form = new FormData(); form.append("image", file);
    try { const uploaded = await request("/api/admin/uploads", { method: "POST", body: form }); document.querySelector("#campaign-organizer-profile-image").value = uploaded.url; }
    catch (issue) { document.querySelector("#campaign-notice").textContent = issue.message; }
  });
  document.querySelector("#campaign-form").addEventListener("submit", async event => {
    event.preventDefault();
    const notice = document.querySelector("#campaign-notice"); notice.textContent = "";
    const input = {
      title: document.querySelector("#campaign-title").value,
      summary: document.querySelector("#campaign-summary").value,
      story: document.querySelector("#campaign-story").value,
      image: document.querySelector("#campaign-image").value,
      category: document.querySelector("#campaign-category").value,
      organizerName: document.querySelector("#campaign-organizer-name").value,
      organizerLocation: [document.querySelector("#campaign-organizer-city").value.trim(), document.querySelector("#campaign-organizer-region").value, document.querySelector("#campaign-organizer-country").value].filter(Boolean).join(", "),
      organizerProfileImage: document.querySelector("#campaign-organizer-profile-image").value,
      organizerBio: document.querySelector("#campaign-organizer-bio").value,
      goal: Math.round(Number(document.querySelector("#campaign-goal").value) * 100),
      reportedRaised: Math.round(Number(document.querySelector("#campaign-reported-raised").value) * 100),
      reportedDonationCount: Math.round(Number(document.querySelector("#campaign-reported-donations").value)),
      published: document.querySelector("#campaign-published").checked,
      featured: document.querySelector("#campaign-featured").checked
    };
    const id = document.querySelector("#campaign-id").value;
    try { await request(id ? `/api/admin/fundraisers/${id}` : "/api/admin/fundraisers", { method: id ? "PUT" : "POST", body: JSON.stringify(input) }); await renderDashboard(); }
    catch (issue) { notice.textContent = issue.message; }
  });
  document.querySelector("#campaign-update-form").addEventListener("submit", async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector("button[type=submit]");
    const notice = document.querySelector("#update-notice");
    button.disabled = true;
    button.textContent = "Publishing…";
    notice.textContent = "";
    try {
      await request(`/api/admin/fundraisers/${encodeURIComponent(form.querySelector("#update-campaign").value)}/updates`, {
        method: "POST",
        body: JSON.stringify({ title: form.querySelector("#update-title").value, body: form.querySelector("#update-body").value })
      });
      form.reset();
      notice.textContent = "Update published. It now appears on the fundraiser page.";
    } catch (issue) {
      notice.textContent = issue.message;
    } finally {
      button.disabled = false;
      button.textContent = "Publish update";
    }
  });
}

async function renderInfoPage(kind) {
  const isPrivacy = kind === "privacy";
  const title = isPrivacy ? "Privacy, with care" : "Terms of service";
  appRoot.innerHTML = `${header()}<main class="page-wrap page-shell"><div class="detail-main"><span class="eyebrow">Kindwell policies</span><h1>${title}</h1><p class="detail-story">${isPrivacy ? "Kindwell collects only the information needed to operate this service. Donation payments are handled by our payment partner; Kindwell never receives or stores your full card number or security code. We retain a donor name (or anonymous preference), gift amount, campaign, and payment status for transparent recordkeeping. We do not sell personal information. Contact hello@kindwell.care with privacy questions or requests." : "Kindwell provides community fundraising pages operated by a single administrator. Gifts are processed by our payment partner and are subject to its terms and payment processing charges. A gift is recorded as confirmed only after the payment provider verifies it. Refund requests are reviewed individually by contacting hello@kindwell.care. Campaign stories and goals are maintained by the Kindwell administrator. Kindwell may update these terms as the service evolves."}</p></div></main>${footer()}`;
  if (isPrivacy) document.querySelector(".detail-main").insertAdjacentHTML("beforeend", `<p class="detail-story">The name and text submitted with a fundraiser comment are public. If you choose to provide an email, it stays private and may be used by the Kindwell team to reply. Administrators can hide comments. Please do not include private information in your name or comment.</p><p class="detail-story">Fundraiser applicants provide contact details and campaign information for review and campaign management. Identity verification is hosted by Persona; Kindwell does not collect or store full Social Security numbers. Persona verification records and private application files are scheduled for deletion 30 days after a fundraiser is published. Applicant contact details are kept privately while the campaign is active so the team can manage it. Campaign details and approved campaign images become public if an application is published.</p>`);
  document.title = `${title} | Kindwell`; setupMenu();
}

async function renderStart(step) {
  document.title = "Start a fundraiser | Kindwell";
  if (step === "done") {
    const reference = new URLSearchParams(location.search).get("reference");
    appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><span class="success-mark">✓</span><h1>Thank you for starting a fundraiser on KindWell</h1><p>We will reach out to you on the email you added in the form when your fundraiser is ready.</p>${reference ? `<p>Reference: <strong>${esc(reference)}</strong></p>` : ""}<a class="button" href="/">Back to Kindwell</a></section></main>${footer()}`;
    setupMenu();
    return;
  }
  const stepNumber = Number(step);
  if (!Number.isInteger(stepNumber) || stepNumber < 1 || stepNumber > 19) { location.replace("/start/1"); return; }
  appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><p class="notice" id="start-error" role="status">Loading your saved application…</p></section></main>${footer()}`;
  setupMenu();
  try {
    let response;
    try { response = await request("/api/applications/current"); }
    catch (issue) {
      if (!issue.message.includes("No saved fundraiser application was found")) throw issue;
      response = await request("/api/applications/draft", { method: "POST", body: "{}" });
    }
    const { application, files } = response;
    if (application.status === "pending_review" || application.status === "published" || application.status === "rejected") {
      appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><span class="success-mark">${application.status === "rejected" ? "!" : "✓"}</span><h1>${application.status === "pending_review" ? "Application under review" : application.status === "published" ? "Your fundraiser is live" : "Application update"}</h1><p>${application.status === "pending_review" ? "Your application is with our team. We’ll email you when there’s an update." : application.status === "published" ? "Your fundraiser has been approved and published." : "Our team has reviewed your application. Check your email for the review outcome."}</p><p>Reference: <strong>${esc(application.reference)}</strong></p><a class="button" href="/">Back to Kindwell</a></section></main>${footer()}`;
      setupMenu();
      return;
    }
    if (stepNumber > application.currentStep) { location.replace(`/start/${application.currentStep}`); return; }

    const steps = [
      { title: "What is your full legal name?", hint: "This stays private and is used to manage the fundraiser.", field: `<label for="app-name">Full legal name</label><input id="app-name" maxlength="100" autocomplete="name" required>` },
      { title: "What country do you live in?", hint: "Enter your country of residence.", field: `<label for="app-country">Country of residence</label><input id="app-country" maxlength="100" autocomplete="country-name" required>` },
      { title: "What is your full address?", hint: "Enter the address where you live.", field: `<label for="app-address">Full address</label><textarea id="app-address" maxlength="300" autocomplete="street-address" required></textarea>` },
      { title: "What is your phone number?", hint: "Include your country code.", field: `<label for="app-phone">Phone number with country code</label><input id="app-phone" type="tel" maxlength="30" autocomplete="tel" required placeholder="+1 555 0100">` },
      { title: "What email address should we use?", hint: "We will contact you at this email when your fundraiser is ready.", field: `<label for="app-email">Email address</label><input id="app-email" type="email" maxlength="254" autocomplete="email" required>` },
      { title: "What is the fundraiser title?", hint: "Choose a clear title that describes the fundraiser.", field: `<label for="app-title">Fundraiser title</label><input id="app-title" maxlength="100" minlength="5" required>` },
      { title: "Which category fits your fundraiser?", hint: "Choose the closest category.", field: `<label for="app-category">Category</label><select id="app-category" required><option value="">Choose a category</option>${CATEGORY_NAMES.map(category => `<option>${esc(category)}</option>`).join("")}</select>` },
      { title: "Who will benefit?", hint: "Enter the name of the person or organization.", field: `<label for="app-beneficiary">Beneficiary name</label><input id="app-beneficiary" maxlength="100" required>` },
      { title: "Which country is the beneficiary in?", hint: "Enter the beneficiary’s country.", field: `<label for="app-beneficiary-country">Beneficiary’s country</label><input id="app-beneficiary-country" maxlength="100" required>` },
      { title: "Who are you raising this for?", hint: "Choose your relationship to the beneficiary.", field: `<label for="app-beneficiary-relationship">Relationship</label><select id="app-beneficiary-relationship" required><option value="">Choose a relationship</option><option>Myself</option><option>Family member</option><option>Friend</option><option>Organization</option><option>Other</option></select>` },
      { title: "How much do you need to raise?", hint: "Enter your fundraising goal in USD.", field: `<label for="app-goal">Fundraising goal (USD)</label><input id="app-goal" type="number" min="1" max="1000000" step="0.01" inputmode="decimal" required>` },
      { title: "What is your short description?", hint: "Write a clear one- or two-sentence summary.", field: `<label for="app-summary">Short description</label><textarea id="app-summary" minlength="20" maxlength="220" required></textarea>` },
      { title: "What is the full story?", hint: "Explain what happened, why help is needed, how the funds will be used, and how you will share updates.", field: `<label for="app-story">Fundraiser story</label><textarea id="app-story" minlength="100" maxlength="12000" required></textarea>` },
      { title: "Add a photo of the person being helped", hint: "Upload a clear JPG, PNG, or WebP image.", field: `<label for="app-beneficiary-photo">Beneficiary photo</label><input id="app-beneficiary-photo" type="file" accept="image/jpeg,image/png,image/webp" required><div id="app-upload-status" class="application-file-list"></div>` },
      { title: "Add a photo of the person raising the fundraiser", hint: "Upload a clear JPG, PNG, or WebP image.", field: `<label for="app-organizer-photo">Organizer photo</label><input id="app-organizer-photo" type="file" accept="image/jpeg,image/png,image/webp" required><div id="app-upload-status" class="application-file-list"></div>` },
      { title: "Add your profile picture", hint: "Upload a clear JPG, PNG, or WebP image.", field: `<label for="app-profile-photo">Profile picture</label><input id="app-profile-photo" type="file" accept="image/jpeg,image/png,image/webp" required><div id="app-upload-status" class="application-file-list"></div>` },
      { title: "How would you like to verify your identity?", hint: "Choose NNSC or a government-issued ID.", field: `<label for="app-identity-method">Identity method</label><select id="app-identity-method" required><option value="">Choose one</option><option>NNSC</option><option>Government-issued ID</option></select>` },
      { title: "Provide your identity details", hint: "Enter your NNSC number or upload a picture of your government-issued ID.", field: `<div id="app-nnsc-wrap" hidden><label for="app-nnsc">NNSC number</label><input id="app-nnsc" maxlength="80" autocomplete="off"></div><div id="app-government-id-wrap" hidden><label for="app-government-id">Government-issued ID picture</label><input id="app-government-id" type="file" accept="image/jpeg,image/png,image/webp"><div id="app-upload-status" class="application-file-list"></div></div>` },
      { title: "Review and submit", hint: "Check your details before sending this application to KindWell for review.", field: `<div id="application-review-summary"></div><p class="field-hint">By submitting, you confirm that the information is accurate and that you have permission to raise funds for the named beneficiary.</p>` }
    ];
    const current = steps[stepNumber - 1];
    const progress = steps.map((_, index) => `<span style="flex:1;height:5px;border-radius:5px;background:${index < stepNumber ? "#2f6f4f" : "#e0e7df"}"></span>`).join("");
    appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel application-form-panel"><div class="application-progress" aria-label="Step ${stepNumber} of ${steps.length}">${progress}</div><p class="eyebrow">Saved automatically · Step ${stepNumber} of ${steps.length}</p><h1>${esc(current.title)}</h1><p>${esc(current.hint)}</p><form id="start-form" class="admin-form">${current.field}<p class="notice" id="start-error" role="alert"></p><div class="application-form-actions">${stepNumber > 1 ? `<a class="button button-light" href="/start/${stepNumber - 1}">Back</a>` : ""}${stepNumber < 19 ? `<button class="button" type="submit">Save and continue</button>` : `<button class="button" type="submit">Submit application</button>`}</div></form></section></main>${footer()}`;
    setupMenu();
    const setValue = (selector, value) => { const element = document.querySelector(selector); if (element) element.value = value ?? ""; };
    const valueMap = {
      1: ["#app-name", application.name], 2: ["#app-country", application.country], 3: ["#app-address", application.address],
      4: ["#app-phone", application.phone], 5: ["#app-email", application.email], 6: ["#app-title", application.title],
      7: ["#app-category", application.category], 8: ["#app-beneficiary", application.beneficiaryName],
      9: ["#app-beneficiary-country", application.beneficiaryCountry], 10: ["#app-beneficiary-relationship", application.beneficiaryRelationship],
      11: ["#app-goal", application.targetAmount], 12: ["#app-summary", application.shortDescription],
      13: ["#app-story", application.story], 17: ["#app-identity-method", application.identityMethod]
    };
    if (valueMap[stepNumber]) setValue(...valueMap[stepNumber]);

    const photoKinds = { 14: "beneficiary_photo", 15: "organizer_photo", 16: "profile_photo" };
    if (photoKinds[stepNumber]) {
      const kind = photoKinds[stepNumber];
      const input = document.querySelector(`#${stepNumber === 14 ? "app-beneficiary-photo" : stepNumber === 15 ? "app-organizer-photo" : "app-profile-photo"}`);
      const status = document.querySelector("#app-upload-status");
      const existing = files.find(file => file.kind === kind);
      if (existing) status.innerHTML = `<a href="${esc(existing.url)}" target="_blank" rel="noopener">${esc(existing.name)}</a> uploaded`;
      input.addEventListener("change", async event => {
        const file = event.target.files[0]; if (!file) return;
        const formData = new FormData(); formData.append("image", file); formData.append("kind", kind);
        try { const uploaded = await request("/api/applications/current/files", { method: "POST", body: formData }); const index = files.findIndex(item => item.kind === kind); if (index >= 0) files.splice(index, 1); files.push(uploaded); status.textContent = "Photo uploaded."; input.required = false; }
        catch (issue) { document.querySelector("#start-error").textContent = issue.message; }
      });
    }

    if (stepNumber === 17) setValue("#app-identity-method", application.identityMethod);
    if (stepNumber === 18) {
      const method = application.identityMethod || "";
      const nnscWrap = document.querySelector("#app-nnsc-wrap");
      const governmentWrap = document.querySelector("#app-government-id-wrap");
      nnscWrap.hidden = method !== "NNSC";
      governmentWrap.hidden = method !== "Government-issued ID";
      setValue("#app-nnsc", application.identityNumber);
      const identityInput = document.querySelector("#app-government-id");
      if (method === "Government-issued ID") identityInput.required = true;
      const existing = files.find(file => file.kind === "government_id");
      if (existing) document.querySelector("#app-upload-status").innerHTML = `<a href="${esc(existing.url)}" target="_blank" rel="noopener">${esc(existing.name)}</a> uploaded`;
      identityInput.addEventListener("change", async event => {
        const file = event.target.files[0]; if (!file) return;
        const formData = new FormData(); formData.append("image", file); formData.append("kind", "government_id");
        try { const uploaded = await request("/api/applications/current/files", { method: "POST", body: formData }); files.push(uploaded); document.querySelector("#app-upload-status").textContent = "ID uploaded."; identityInput.required = false; }
        catch (issue) { document.querySelector("#start-error").textContent = issue.message; }
      });
    }
    if (stepNumber === 19) {
      document.querySelector("#application-review-summary").innerHTML = `<dl class="application-review-summary"><dt>Organizer</dt><dd>${esc(application.name)} · ${esc(application.email)} · ${esc(application.phone)}<br>${esc(application.address)}</dd><dt>Fundraiser</dt><dd>${esc(application.title)} · ${esc(application.category)} · ${money(Math.round((application.targetAmount || 0) * 100))} USD</dd><dt>Beneficiary</dt><dd>${esc(application.beneficiaryName)} · ${esc(application.beneficiaryCountry)} · ${esc(application.beneficiaryRelationship)}</dd><dt>Short description</dt><dd>${esc(application.shortDescription)}</dd><dt>Identity</dt><dd>${esc(application.identityMethod)}${application.identityMethod === "NNSC" ? ` · ${esc(application.identityNumber)}` : ""}</dd><dt>Private files</dt><dd>${files.length} uploaded</dd></dl>`;
    }

    document.querySelector("#start-form").addEventListener("submit", async event => {
      event.preventDefault();
      const button = event.currentTarget.querySelector("button[type=submit]");
      const error = document.querySelector("#start-error");
      error.textContent = "";
      button.disabled = true;
      try {
        if (stepNumber === 19) {
          await request("/api/applications/current/submit", { method: "POST", body: "{}" });
          location.assign(`/start/done?reference=${encodeURIComponent(application.reference)}`);
          return;
        }
        let values = {};
        if (stepNumber === 1) values = { name: document.querySelector("#app-name").value };
        else if (stepNumber === 2) values = { country: document.querySelector("#app-country").value };
        else if (stepNumber === 3) values = { address: document.querySelector("#app-address").value };
        else if (stepNumber === 4) values = { phone: document.querySelector("#app-phone").value };
        else if (stepNumber === 5) values = { email: document.querySelector("#app-email").value };
        else if (stepNumber === 6) values = { title: document.querySelector("#app-title").value };
        else if (stepNumber === 7) values = { category: document.querySelector("#app-category").value };
        else if (stepNumber === 8) values = { beneficiaryName: document.querySelector("#app-beneficiary").value };
        else if (stepNumber === 9) values = { beneficiaryCountry: document.querySelector("#app-beneficiary-country").value };
        else if (stepNumber === 10) values = { beneficiaryRelationship: document.querySelector("#app-beneficiary-relationship").value };
        else if (stepNumber === 11) values = { targetAmount: Number(document.querySelector("#app-goal").value), currency: "USD" };
        else if (stepNumber === 12) values = { shortDescription: document.querySelector("#app-summary").value };
        else if (stepNumber === 13) values = { story: document.querySelector("#app-story").value };
        else if ([14, 15, 16].includes(stepNumber)) {
          const kind = photoKinds[stepNumber];
          if (!files.some(file => file.kind === kind)) throw new Error("Upload the required photo before continuing.");
        } else if (stepNumber === 17) values = { identityMethod: document.querySelector("#app-identity-method").value };
        else if (stepNumber === 18) {
          const method = application.identityMethod;
          if (method === "Government-issued ID" && !files.some(file => file.kind === "government_id")) throw new Error("Upload a picture of your government-issued ID before continuing.");
          values = { identityMethod: method, identityNumber: method === "NNSC" ? document.querySelector("#app-nnsc").value : "" };
        }
        await request("/api/applications/current", { method: "PUT", body: JSON.stringify({ step: stepNumber, ...values }) });
        location.assign(`/start/${stepNumber + 1}`);
      } catch (issue) { error.textContent = issue.message; button.disabled = false; }
    });
  } catch (issue) {
    const error = document.querySelector("#start-error");
    if (error) error.textContent = issue.message;
  }
}

async function renderWithdrawal() {
  document.title = "Request a withdrawal | Kindwell";
  appRoot.innerHTML = `${header()}<main class="auth-wrap"><section class="auth-panel"><h1>Request a withdrawal</h1><p>Complete this form after your fundraiser reaches its goal. We will review the details and contact you using the information provided.</p><p class="notice">KindWell charges a 10% to 15% service fee on every withdrawal. The exact fee will be confirmed before your withdrawal is processed.</p><form id="withdrawal-form" class="admin-form"><label for="withdrawal-link">Fundraiser link</label><input id="withdrawal-link" type="url" autocomplete="url" required placeholder="https://kindwell.care/fundraisers/…"><label for="withdrawal-phone">Phone number with country code</label><input id="withdrawal-phone" type="tel" autocomplete="tel" required placeholder="+1 555 0100"><label for="withdrawal-social-platform">Social media platform</label><select id="withdrawal-social-platform" required><option value="">Choose a platform</option><option>TikTok</option><option>Facebook</option><option>Instagram</option><option>Other</option></select><label for="withdrawal-social-handle">Social media handle</label><input id="withdrawal-social-handle" maxlength="100" required placeholder="@yourhandle"><fieldset class="withdrawal-methods"><legend>How would you like to get paid?</legend><label><input type="radio" name="withdrawal-method" value="Crypto" required><span aria-hidden="true">₿</span> Crypto</label><label><input type="radio" name="withdrawal-method" value="Bank transfer" required><span aria-hidden="true">🏦</span> Bank transfer</label><label><input type="radio" name="withdrawal-method" value="Cash App" required><span aria-hidden="true">$</span> Cash App</label><label><input type="radio" name="withdrawal-method" value="PayPal" required><span aria-hidden="true">P</span> PayPal</label><label><input type="radio" name="withdrawal-method" value="Venmo" required><span aria-hidden="true">V</span> Venmo</label><label><input type="radio" name="withdrawal-method" value="Wire transfer" required><span aria-hidden="true">↔</span> Wire transfer</label></fieldset><div id="withdrawal-payment-details" class="admin-form" hidden></div><p class="field-hint">For security, we do not collect Social Security numbers through this form. The review team may request secure verification through an approved process.</p><button class="button" type="submit">Submit withdrawal request</button><p class="notice" id="withdrawal-notice" role="status"></p></form></section></main>${footer()}`;
  setupMenu();
  const paymentDetails = document.querySelector("#withdrawal-payment-details");
  document.querySelectorAll('input[name="withdrawal-method"]').forEach(radio => radio.addEventListener("change", () => {
    const method = radio.value;
    paymentDetails.hidden = false;
    const tagField = label => `<label>${esc(label)}<input id="withdrawal-payment-tag" maxlength="100" required></label>`;
    paymentDetails.innerHTML = method === "Crypto"
      ? `<label for="withdrawal-crypto-network">Crypto network</label><select id="withdrawal-crypto-network" required><option value="">Choose a network</option><option>Bitcoin</option><option>Ethereum</option><option>USDT</option><option>Other</option></select><label for="withdrawal-wallet-address">Wallet address</label><input id="withdrawal-wallet-address" maxlength="180" required>`
      : method === "Bank transfer"
        ? `<label for="withdrawal-account-name">Account holder name</label><input id="withdrawal-account-name" maxlength="100" required><label for="withdrawal-bank-name">Bank name</label><input id="withdrawal-bank-name" maxlength="100" required><label for="withdrawal-account-number">Account number</label><input id="withdrawal-account-number" maxlength="80" required><label for="withdrawal-routing-number">Routing / sort code</label><input id="withdrawal-routing-number" maxlength="80" required>`
        : method === "Wire transfer"
          ? `<label for="withdrawal-account-name">Account holder name</label><input id="withdrawal-account-name" maxlength="100" required><label for="withdrawal-bank-name">Bank name</label><input id="withdrawal-bank-name" maxlength="100" required><label for="withdrawal-account-number">Account number</label><input id="withdrawal-account-number" maxlength="80" required><label for="withdrawal-routing-number">Routing number / SWIFT / IBAN</label><input id="withdrawal-routing-number" maxlength="80" required><label for="withdrawal-bank-address">Bank address</label><input id="withdrawal-bank-address" maxlength="200" required>`
          : tagField(`${method} tag`);
  }));
  document.querySelector("#withdrawal-form").addEventListener("submit", async event => {
    event.preventDefault();
    const button = event.currentTarget.querySelector("button[type=submit]");
    const notice = document.querySelector("#withdrawal-notice");
    button.disabled = true;
    notice.textContent = "Submitting…";
    try {
      await request("/api/withdrawals", { method: "POST", body: JSON.stringify({
        fundraiserLink: document.querySelector("#withdrawal-link").value,
        phone: document.querySelector("#withdrawal-phone").value,
        socialPlatform: document.querySelector("#withdrawal-social-platform").value,
        socialHandle: document.querySelector("#withdrawal-social-handle").value,
        paymentMethod: document.querySelector('input[name="withdrawal-method"]:checked')?.value || "",
        paymentDetails: [...document.querySelectorAll("#withdrawal-payment-details input, #withdrawal-payment-details select")].map(element => ({ name: element.id, value: element.value }))
      }) });
      document.querySelector("#withdrawal-form").reset();
      notice.textContent = "Your withdrawal is in process. We will let you know when it is ready.";
    } catch (issue) { notice.textContent = issue.message; }
    button.disabled = false;
  });
}

async function start() {
  await loadCsrf();
  const pathname = decodeURIComponent(location.pathname);
  if (pathname.startsWith("/start/")) return renderStart(pathname.slice("/start/".length).replace(/\/$/, ""));
  if (pathname === "/withdrawal") return renderWithdrawal();
  if (pathname === "/login") return renderPublicLogin();
  if (pathname === "/signup") return renderSignup();
  if (pathname === "/payment-demo" || pathname === "/payment-demo/") return renderPaymentDemo();
  if (pathname === "/forgot-password") return renderForgotPassword();
  if (pathname === "/reset-password") return renderResetPassword();
  if (pathname === "/fundraisers" || pathname === "/fundraisers/") return renderOngoing();
  if (pathname === "/community" || pathname === "/community/") return renderCommunity();
  if (pathname === "/people" || pathname === "/people/") return renderPeople();
  if (pathname === "/categories" || pathname === "/categories/") return renderCategories();
  if (pathname === "/admin" || pathname === "/admin/") return renderAdmin();
  if (pathname === "/thank-you") return renderThankYou();
  if (pathname === "/privacy") return renderInfoPage("privacy");
  if (pathname === "/contact" || pathname === "/contact/") return renderContact();
  if (pathname === "/terms") return renderInfoPage("terms");
  if (pathname.startsWith("/fundraisers/")) return renderDetail(pathname.slice("/fundraisers/".length));
  if (pathname.startsWith("/people/")) return renderPerson(pathname.slice("/people/".length));
  return renderHome();
}

start();
