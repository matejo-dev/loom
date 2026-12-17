// The panel's Suggestions tab: read at each read of the panel and when the
// tab is selected (GET /tray/suggestions, what list_suggestions answers by default, which logs nothing), so that the tab's
// name counts the suggestions it shows wherever the user is. While the tab is selected and the page visible, the cards drawn
// are reported shown (POST /tray/suggestions/shown), and the daemon logs each once. Each
// suggestion is a card with its text, its source line and three answers: "Remind me" and "Write it down" hand it to the box
// (panel.js), the first with the cursor at the end of the text for the user to add when, the second with "No reminder"; the
// box saves the line with the suggestion, which then leaves the tab. "Ignore" sends POST /tray/suggestions/ignore and the card
// leaves the tab at once. Under the cards, each type hidden, with "Show again" (POST /tray/suggestions/show). Every reason
// for a refusal is the daemon's, shown as it comes.
// The page's own words here: the tab's name and heading, "No suggestions.", "Remind me", "Write it down", "Ignore",
// "Hidden: ", " ignored", "Show again" and "loom does not answer.".
'use strict';

(() => {
  const state = {
    // The last listing read: the suggestions shown and the hidden types.
    listing: { suggestions: [], hidden: [] },
    // The number of the last read asked, so that an older answer is not drawn over a newer one.
    asked: 0,
    // The suggestions ignored on this page whose answer is on its way: their cards stay off the tab.
    ignoring: new Set(),
    // The suggestions this page already reported shown; the daemon logs each once whatever the page sends.
    reported: new Set(),
  };

  const $ = (selector) => document.querySelector(selector);

  // An element with its attributes and children; text is always set as text, never as markup.
  function el(tag, attributes, ...children) {
    const node = document.createElement(tag);
    for (const [name, value] of Object.entries(attributes ?? {})) {
      if (value === null || value === undefined || value === false) continue;
      if (name === 'text') node.textContent = value;
      else if (name.startsWith('on')) node.addEventListener(name.slice(2), value);
      else node.setAttribute(name, value === true ? '' : String(value));
    }
    for (const child of children) {
      if (child !== null && child !== undefined) node.append(child);
    }
    return node;
  }

  function call(method, path, body) {
    const init = { method, credentials: 'same-origin', cache: 'no-store', headers: {} };
    if (body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(body);
    }
    return fetch(path, init);
  }

  // The reason the daemon gave for a refusal (a problem's detail), else its status.
  async function reasonOf(response) {
    try {
      const problem = await response.json();
      if (problem && typeof problem.detail === 'string' && problem.detail.length > 0) return problem.detail;
    } catch {
      // Not a problem document: the status says it.
    }
    return `loom answered ${response.status}.`;
  }

  function refused(reason) {
    const band = $('#suggestions-refused');
    band.textContent = reason ?? '';
    band.hidden = !reason;
  }

  // ---- Reading ----

  async function load() {
    const mine = ++state.asked;
    let response;
    try {
      response = await call('GET', '/tray/suggestions');
    } catch {
      if (mine === state.asked) refused('loom does not answer.');
      return;
    }
    if (mine !== state.asked) return;
    // Signed out: panel.js shows the sign-in on its own read.
    if (response.status === 401) return;
    if (!response.ok) {
      refused(await reasonOf(response));
      return;
    }
    const listing = await response.json();
    if (mine !== state.asked) return;
    shown(listing);
  }

  // A listing the daemon answered, a read's or a command's.
  function shown(listing) {
    state.listing = { suggestions: listing.suggestions ?? [], hidden: listing.hidden ?? [] };
    draw();
  }

  // ---- Drawing ----

  function draw() {
    const suggestions = state.listing.suggestions.filter((s) => !state.ignoring.has(s.id));
    const root = $('#suggestions');
    root.querySelector('.cards').replaceChildren(...suggestions.map(card));
    root.querySelector('.empty').hidden = suggestions.length > 0;
    count(suggestions.length);

    const hidden = state.listing.hidden;
    $('#suggestions-hidden').replaceChildren(...hidden.map(hiddenType));
    $('#suggestions-hidden').hidden = hidden.length === 0;
    report(suggestions);
  }

  // The cards the user can see: the tab selected and the page visible. Only those not reported yet are sent; a report that
  // fails is sent again at the next drawing.
  async function report(suggestions) {
    const selected = $('#tab-suggestions').getAttribute('aria-selected') === 'true';
    if (!selected || document.visibilityState !== 'visible') return;
    const ids = suggestions.map((s) => s.id).filter((id) => !state.reported.has(id));
    if (ids.length === 0) return;
    ids.forEach((id) => state.reported.add(id));
    let taken = false;
    try {
      const response = await call('POST', '/tray/suggestions/shown', { ids });
      taken = response.ok;
    } catch {
      taken = false;
    }
    if (!taken) ids.forEach((id) => state.reported.delete(id));
  }

  // The tab's name counts the suggestions it shows; none shows no number, as the tabs of cards.
  function count(shownNow) {
    $('#tab-suggestions .count').textContent = shownNow > 0 ? `${shownNow}` : '';
  }

  // One suggestion: its text, where it came from and when, and its three answers.
  function card(suggestion) {
    return el(
      'article',
      { class: 'card', 'data-suggestion': suggestion.id },
      el(
        'div',
        { class: 'answer' },
        el('p', { class: 'step', text: suggestion.text }),
        el('p', { class: 'source muted', title: suggestion.sourceLine, text: suggestion.sourceLine }),
        el(
          'div',
          { class: 'options choices' },
          option('Remind me', () => write(suggestion, false)),
          option('Write it down', () => write(suggestion, true)),
          option('Ignore', (event) => ignore(event.target.closest('article'), suggestion)),
        ),
      ),
    );
  }

  function option(text, onclick) {
    return el('div', { class: 'option' }, el('button', { type: 'button', text, onclick }));
  }

  // A type hidden: which, how many were ignored, and "Show again".
  function hiddenType(type) {
    return el(
      'p',
      { class: 'hidden-type', 'data-type': type.type },
      el('span', { class: 'muted', text: `Hidden: ${type.label}, ${type.ignored} ignored ` }),
      el('button', { type: 'button', text: 'Show again', onclick: () => showAgain(type.type) }),
    );
  }

  // ---- Answers ----

  // "Remind me" and "Write it down": the box (panel.js) takes the text and the suggestion; the card stays until the box saves.
  function write(suggestion, noReminder) {
    document.dispatchEvent(new CustomEvent('loom:write-suggestion', { detail: { id: suggestion.id, text: suggestion.text, noReminder } }));
  }

  // "Ignore": the card leaves the tab at once; the daemon's listing after the change is drawn, or the card comes back with
  // the daemon's reason.
  async function ignore(article, suggestion) {
    refused(null);
    state.ignoring.add(suggestion.id);
    article?.remove();
    count(state.listing.suggestions.filter((s) => !state.ignoring.has(s.id)).length);
    await command('/tray/suggestions/ignore', { id: suggestion.id }, () => state.ignoring.delete(suggestion.id));
  }

  async function showAgain(type) {
    refused(null);
    await command('/tray/suggestions/show', { type }, () => {});
  }

  // A command of the tab; done() runs once it is answered, whatever the answer.
  async function command(path, body, done) {
    state.asked += 1;
    let response;
    try {
      response = await call('POST', path, body);
    } catch {
      done();
      refused('loom does not answer.');
      draw();
      return;
    }
    done();
    if (response.status === 401) return;
    if (!response.ok) {
      refused(await reasonOf(response));
      draw();
      return;
    }
    shown(await response.json());
  }

  // ---- Start ----

  $('#tab-suggestions').addEventListener('loom:selected', load);
  document.addEventListener('loom:read', load);
})();
