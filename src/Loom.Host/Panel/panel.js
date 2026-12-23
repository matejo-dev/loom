// The panel page: a second client of the tray API. It renders what the daemon
// sends (GET /tray/panel) and forwards the user's clicks; every label, option and rule comes from the daemon.
// The page is in tabs, the box above them, and Settings opens from its button at the top in place of the tabs' panels;
// this script owns the tabs and that button, and the Settings, People and Meetings scripts read their own panel when it
// is shown. After each read it tells the other scripts (loom:read), so that the
// Suggestions tab counts what it shows wherever the user is, and its box takes a suggestion
// handed to it (loom:write-suggestion) and saves the line with it.
// The page's own words are few: the tabs' names and their sections' headings, "Digest", "Details", "Send", "Undo", "Not
// sent", "Not undone", "Merge", the names of the postpone box ("How many", "Unit") and of a candidate's check box, the box's
// "Write something down", "Saved" and "Remove the image", the "Yes" of the box's offer to remember a name, the sign-in and
// the notification, and the check box "Folder view" of the tabs of cards.
'use strict';

(() => {
  // The daemon is read every 30 seconds, and at once when the page becomes visible.
  const READ_EVERY_MS = 30_000;
  // How long a line written down shows "Saved" and "Undo". An answer has no such moment: it is sent at
  // once, and its "Undo" is the daemon's.
  const SAVED_MS = 5_000;
  // The box reads the line again this long after the last key.
  const CAPTURE_PAUSE_MS = 150;
  // A notification says only that loom has something to look at: no title, step or option.
  const NOTIFICATION_TITLE = 'loom';
  const NOTIFICATION_BODY = 'loom has something to look at';
  // The daemon's name of the "someone else's" option, which needs a name.
  const SOMEONE_ELSE = 'someone_else';
  // Only a page on https is a link; any other address the daemon sent stays text.
  const LINKABLE = /^https:\/\//i;
  // The tabs of cards, each with its check box "Folder view".
  const CARD_TABS = ['now', 'list', 'waiting', 'deferred', 'answered'];
  // The setting that turns the folder view on in every tab of cards when the page opens.
  const FOLDER_VIEW_SETTING = 'Panel:FolderView';

  const state = {
    // The panel last read, and its JSON text, so that an unchanged read does not draw the page again.
    panel: null,
    text: null,
    reads: 0,
    // What Now held that was already notified, or null before the first read after the page opened, which notifies
    // nothing since the user is looking at the page.
    notified: null,
    // False until the first read after the page opened or signed in has chosen the tab the page opens on; a later read never changes the tab.
    opened: false,
    // The card an undo just put back, by id, whose tab the next read opens; null otherwise.
    reveal: null,
    // The tab that was selected when Settings opened, which closing it selects again; null before.
    beforeSettings: null,
    // The cards whose answer, or the answers whose undo, is on its way, by id: while any is, the page is not drawn again.
    pending: new Set(),
    // Why an answer was not taken, by card id, shown on its card until the daemon no longer lists it.
    refusals: new Map(),
    // Why an undo was refused, by answer id, shown on the answered card until the daemon no longer lists it.
    undoRefusals: new Map(),
    // The choices made on a card of several steps, by decision id, then by step id.
    choices: new Map(),
    // The candidates checked for merging, by plan id.
    merging: new Set(),
    // The tabs of cards shown in the folder view, by tab id, and the folders closed in it, by tab id and
    // folder name, kept across reads. The setting is read once per page opened or signed in to.
    // A box the user changed since the page opened is left as they set it when the setting is read, until the setting is
    // saved again.
    folderView: new Set(),
    closedFolders: new Set(),
    folderSettingRead: false,
    folderBoxesChanged: new Set(),
    // The box: the quick time picked or null, "No reminder" picked, the pause after the last key, the
    // number of the last reading asked, so that an older answer is not drawn over a newer one, and the "Saved" moment; the
    // image pasted into it, a File, or null, and the address its thumbnail is drawn from.
    // The meeting picked among those the reading offers for a line that waits on a meeting with someone, or null for the
    // daemon's best guess. The suggestion the line acts on, its id, from "Remind me" or "Write
    // it down" of the Suggestions tab until the line is emptied or saved, or null.
    capture: { quick: null, noReminder: false, pause: null, asked: 0, saving: false, saved: null, image: null, imageUrl: null, meeting: null, suggestion: null },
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

  // ---- Reading the daemon ----

  async function read() {
    let response;
    try {
      response = await call('GET', '/tray/panel');
    } catch {
      $('#unreachable').hidden = false;
      return;
    }

    if (response.status === 401) {
      signedOut();
      return;
    }

    if (!response.ok) {
      $('#unreachable').hidden = false;
      return;
    }

    $('#unreachable').hidden = true;
    const panel = await response.json();
    // Before the first draw, so that the cards are drawn once in the view the setting gives, and while the panel is
    // still hidden: from signedIn to openOn nothing waits, so that openOn takes back no tab, nor Settings, opened meanwhile.
    await readFolderViewSetting();
    signedIn();
    notify(panel.now);
    draw(panel, false);
    if (!state.opened) {
      state.opened = true;
      openOn(panel);
    }
    if (state.reveal !== null && state.pending.size === 0) {
      const back = tabHolding(panel, state.reveal);
      state.reveal = null;
      // Settings opened meanwhile stays open: the tab of the card is the one its button goes back to.
      if (back && $('#open-settings').getAttribute('aria-expanded') === 'true') state.beforeSettings = $(`#tab-${back}`);
      else if (back) select($(`#tab-${back}`), false);
    }
    await readVersion();
    state.reads += 1;
    const lastRead = $('#last-read');
    lastRead.textContent = `Read at ${new Date().toLocaleTimeString()}`;
    lastRead.setAttribute('data-reads', String(state.reads));
    document.dispatchEvent(new CustomEvent('loom:read'));
  }

  // The version of the loom that answers, at the foot of the page; read with every read, so that a page left open across
  // an update and its restart shows the new one. A read that fails leaves the line as it was.
  async function readVersion() {
    try {
      const response = await call('GET', '/tray/about');
      if (!response.ok) return;
      const about = await response.json();
      if (typeof about.version === 'string') $('#version').textContent = `loom ${about.version}`;
    } catch {
      // The next read tries again.
    }
  }

  // One notification when Now holds a decision or a digest not notified in this page's life, if the user allowed them.
  // A click brings the page forward on Now, which holds what raised it; nothing is
  // answered from the notification.
  function notify(now) {
    const keys = [];
    if (now) {
      for (const decision of now.decisions) keys.push(`decision:${decision.id}`);
      if (now.digest) keys.push(`digest:${now.digest.until}`);
    }

    if (state.notified === null) {
      state.notified = new Set(keys);
      return;
    }

    const fresh = keys.filter((key) => !state.notified.has(key));
    fresh.forEach((key) => state.notified.add(key));
    if (fresh.length === 0 || !('Notification' in window) || Notification.permission !== 'granted') return;

    const notification = new Notification(NOTIFICATION_TITLE, { body: NOTIFICATION_BODY });
    notification.onclick = () => {
      window.focus();
      select($('#tab-now'), false);
      notification.close();
    };
  }

  // ---- Drawing ----

  // Draws the panel, unless an answer or an undo is on its way: then the panel waits until it settles. An unchanged read
  // draws nothing, so that a name being typed or a choice being made is kept. Now holds the flyout's decisions, with
  // "Later", and the digest's lines; the digest's deferred decisions are cards of Deferred, and its candidates cards of
  // Waiting, so that no card is on the page twice. Your list holds every step waiting with no card of
  // its own, in the daemon's order. Answered holds every answer since the last digest with its "Undo".
  // The four tabs that hold cards show how many.
  function draw(panel, force) {
    const text = JSON.stringify(panel);
    if (!force && text === state.text) return;
    state.panel = panel;
    state.text = text;
    if (state.pending.size > 0) return;

    // Each card goes with its folder; the digest's card, a summary of several sources, has none and stays
    // above the folders.
    const shown = new Set();
    const now = panel.now;
    const nowCards = [];
    let digestCard = null;
    if (now) {
      for (const decision of now.decisions) {
        nowCards.push({ card: decisionCard(decision, now.later), folder: decision.folder });
        shown.add(decision.id);
      }
      if (now.digest && now.digest.lines.length > 0) {
        const lines = now.digest.lines.map((line) => el('li', { text: line.text }));
        digestCard = el('div', { class: 'digest' }, el('h3', { text: 'Digest' }), el('ul', null, ...lines));
      }
    }
    fill('now', nowCards, digestCard);

    fill('waiting', panel.candidates.map((candidate) => {
      shown.add(candidate.id);
      return { card: candidateCard(candidate), folder: candidate.folder };
    }));

    fill('deferred', panel.deferred.map((decision) => {
      shown.add(decision.id);
      return { card: decisionCard(decision, null), folder: decision.folder };
    }));

    fill('list', (panel.list ?? []).map((item) => {
      shown.add(item.id);
      return { card: listCard(item), folder: item.folder };
    }));

    fill('answered', (panel.answered ?? []).map((answer) => {
      shown.add(answer.id);
      return { card: answeredCard(answer), folder: answer.folder };
    }));

    for (const map of [state.refusals, state.choices, state.undoRefusals]) {
      for (const id of [...map.keys()]) {
        if (!shown.has(id)) map.delete(id);
      }
    }
    for (const id of [...state.merging]) {
      if (!shown.has(id)) state.merging.delete(id);
    }
    mergeable();
    for (const [id, count] of Object.entries(counts(panel))) {
      $(`#tab-${id} .count`).textContent = count > 0 ? `${count}` : '';
    }
  }

  // How many cards each of the four tabs that count them holds: Now its decisions, and the digest's
  // card when the digest has lines.
  function counts(panel) {
    const now = panel.now;
    return {
      now: now ? now.decisions.length + (now.digest && now.digest.lines.length > 0 ? 1 : 0) : 0,
      list: (panel.list ?? []).length,
      waiting: panel.candidates.length,
      deferred: panel.deferred.length,
    };
  }

  // Puts a tab's cards in it, in the daemon's order (lead, the digest's card of Now, first). In the folder view
  // the cards are grouped under one heading per folder, the folder's name and how many cards it holds, the folders in the
  // order of their first card and the daemon's "Other" (panel.otherFolder) last; a click on the heading closes or opens the
  // folder, which stays so across reads.
  function fill(tab, items, lead) {
    const root = $(`#${tab}`);
    const shown = lead ? [lead] : [];
    if (!state.folderView.has(tab)) {
      shown.push(...items.map((item) => item.card));
    } else {
      const folders = new Map();
      for (const item of items) {
        const name = item.folder || '';
        if (!folders.has(name)) folders.set(name, []);
        folders.get(name).push(item.card);
      }
      const other = state.panel?.otherFolder;
      const ordered = [...folders].sort(([a], [b]) => (a === other ? 1 : 0) - (b === other ? 1 : 0));
      for (const [name, cards] of ordered) {
        const key = `${tab}\n${name}`;
        const folder = el('details', { class: 'folder', 'data-folder': name },
          el('summary', null, el('span', { class: 'folder-name', text: name }), ' ', el('span', { class: 'count', text: `${cards.length}` })),
          ...cards);
        folder.open = !state.closedFolders.has(key);
        folder.addEventListener('toggle', () => {
          if (folder.open) state.closedFolders.delete(key);
          else state.closedFolders.add(key);
        });
        shown.push(folder);
      }
    }
    root.querySelector('.cards').replaceChildren(...shown);
    root.querySelector('.empty').hidden = shown.length > 0;
  }

  // The check box "Folder view" of a tab of cards turns its folder view on or off, for that tab only.
  function folderViewChanged(tab, on) {
    state.folderBoxesChanged.add(tab);
    if (on) state.folderView.add(tab);
    else state.folderView.delete(tab);
    redraw();
  }

  // Once per page opened or signed in to, and again when Settings saves, the setting decides whether every tab of
  // cards is in the folder view, but a tab whose box the user changed meanwhile; a setting that cannot be read
  // leaves the view off. The page is drawn again only when a tab's view changes: drawing again replaces every card, so
  // their thumbnails would load again for nothing.
  async function readFolderViewSetting() {
    if (state.folderSettingRead) return;
    state.folderSettingRead = true;
    let on = false;
    try {
      const response = await call('GET', '/tray/settings');
      if (response.ok) {
        const page = await response.json();
        on = (page.settings ?? []).some((setting) => setting.key === FOLDER_VIEW_SETTING && String(setting.value) === 'true');
      }
    } catch {
      on = false;
    }
    let changed = false;
    for (const tab of CARD_TABS) {
      if (state.folderBoxesChanged.has(tab)) continue;
      $(`#folder-view-${tab}`).checked = on;
      if (state.folderView.has(tab) === on) continue;
      changed = true;
      if (on) state.folderView.add(tab);
      else state.folderView.delete(tab);
    }
    if (changed) redraw();
  }

  // Settings saved: the setting applies at once to every tab of cards, boxes changed before included.
  function settingsSaved() {
    state.folderSettingRead = false;
    state.folderBoxesChanged.clear();
    readFolderViewSetting();
  }

  // A card hidden at once by an answer leaves its folder's count, and a folder left with no card
  // shown is hidden, until the next read draws the tab again.
  function recountFolder(card) {
    const folder = card.closest('details.folder');
    if (!folder) return;
    const shown = [...folder.children].filter((child) => child.tagName !== 'SUMMARY' && !child.hidden).length;
    folder.querySelector('summary .count').textContent = `${shown}`;
    folder.hidden = shown === 0;
  }

  function redraw() {
    if (state.panel) draw(state.panel, true);
  }

  // One decision, as the flyout draws it: on a card of steps, the title (its trigger or question)
  // and its source in grey, then each step large and bold with its kind of work; a notice keeps its title first. "Details"
  // on demand. On a card of one step every option is a button and one click answers; on a card of several each step's
  // options are choices and "Send" answers once every step has one. "Later" defers the decision, where the card offers it.
  function decisionCard(decision, later) {
    const ofSteps = decision.steps.length > 0;
    const card = el('article', { class: ofSteps ? 'card' : 'card notice', 'data-decision': decision.id });
    const title = el('p', { class: ofSteps ? 'title muted' : 'title' }, decision.title);
    if (decision.stale) title.append(el('span', { class: 'stale muted', text: 'stale' }));
    card.append(title);
    if (decision.sourceLine) card.append(sourceLine(decision.sourceLine, decision.sourceUrl));
    card.append(firstSeen(decision.firstSeenLine));
    if (decision.deepDive) card.append(details(decision.deepDive));

    const answer = el('div', { class: 'answer' });
    const several = decision.steps.length > 1;
    const chosen = several ? (state.choices.get(decision.id) ?? new Map()) : new Map();
    if (several) state.choices.set(decision.id, chosen);
    const send = several ? el('button', { type: 'button', class: 'send', text: 'Send' }) : null;
    const sendable = () => {
      if (send) send.disabled = !decision.steps.every((step) => chosen.has(step.id));
    };

    // What each step's postpone box holds, by step id, read when the answer is sent.
    const boxes = new Map();
    for (const step of decision.steps) {
      const block = el('div', { class: 'step-answer', 'data-step': step.id });
      block.append(el('p', { class: 'step', text: step.description }));
      block.append(el('p', { class: 'action muted', text: step.lateLabel ? `${step.actionLabel} · ${step.lateLabel}` : step.actionLabel }));
      if (step.links.length > 0) block.append(links(step.links));
      if (step.draft && draftLink(step.draft)) block.append(draftLink(step.draft));
      if (step.image) block.append(thumbnail(step.image));
      // One grid of two equal columns for every step, postpone alone on its last row.
      const options = el('div', { class: 'options' });
      let whose = null;
      for (const option of step.options) {
        const cell = el('div', { class: option.postpone ? 'option postpone' : 'option' });
        const box = option.postpone ? postponeBox(option.postpone, !option.available) : null;
        if (box) boxes.set(step.id, box);
        if (several) {
          const mark = el('input', {
            type: 'radio',
            name: `${decision.id}/${step.id}`,
            value: option.kind,
            checked: chosen.get(step.id) === option.kind,
            disabled: !option.available,
          });
          mark.addEventListener('change', () => {
            chosen.set(step.id, option.kind);
            sendable();
          });
          cell.append(el('label', null, mark, ` ${option.label}`));
        } else if (option.kind === SOMEONE_ELSE) {
          whose = whoseRow(card, decision, step, option);
          const row = whose;
          cell.append(el('button', {
            type: 'button',
            text: option.label,
            disabled: !option.available,
            onclick: () => {
              row.hidden = false;
              row.querySelector('input').focus();
            },
          }));
        } else {
          cell.append(el('button', {
            type: 'button',
            text: option.label,
            disabled: !option.available,
            onclick: () => answerDecision(card, decision, [stepAnswer(step.id, option.kind, box, option.meeting)]),
          }));
        }
        if (box) cell.append(box.amount, box.unit);
        options.append(cell);
      }
      block.append(options);
      if (whose) block.append(whose);
      answer.append(block);
    }

    if (send) {
      sendable();
      send.addEventListener('click', () =>
        answerDecision(card, decision, decision.steps.map((step) => stepAnswer(step.id, chosen.get(step.id), boxes.get(step.id)))));
      answer.append(send);
    }

    if (decision.acknowledge) {
      answer.append(el('button', {
        type: 'button',
        class: 'acknowledge',
        text: decision.acknowledge,
        onclick: () => answerDecision(card, decision, []),
      }));
    }

    if (later) {
      answer.append(el('button', { type: 'button', class: 'later', text: later, onclick: () => defer(card, decision) }));
    }

    card.append(answer);
    if (state.refusals.has(decision.id)) card.append(refusalBand(state.refusals.get(decision.id)));
    return card;
  }

  // One candidate, as the digest's card: its title and source line grey, each step large and bold with
  // its kind of work, what it waits for and its links, then its answers as buttons, one click each, in a row of equal
  // columns. A check box picks it for "Merge"; the candidates merged into it are in its details.
  function candidateCard(candidate) {
    const card = el('article', { class: 'card', 'data-candidate': candidate.id });
    const pick = el('input', { type: 'checkbox', class: 'pick', 'aria-label': 'Pick for merging', checked: state.merging.has(candidate.id) });
    pick.addEventListener('change', () => {
      if (pick.checked) state.merging.add(candidate.id);
      else state.merging.delete(candidate.id);
      mergeable();
    });
    card.append(el('p', { class: 'title muted' }, pick, ` ${candidate.title}`));
    card.append(sourceLine(candidate.sourceLine, candidate.sourceUrl));
    card.append(firstSeen(candidate.firstSeenLine));
    if (candidate.deepDive) card.append(details(candidate.deepDive));
    const answer = el('div', { class: 'answer' });
    for (const step of candidate.steps) {
      answer.append(el('p', { class: 'step', text: step.description }));
      answer.append(el('p', { class: 'action muted', text: step.when ? `${step.actionLabel} · ${step.when}` : step.actionLabel }));
      if (step.links.length > 0) answer.append(links(step.links));
    }
    const options = el('div', { class: 'options choices' });
    for (const option of candidate.options) {
      options.append(el('div', { class: 'option' }, el('button', {
        type: 'button',
        text: option.label,
        disabled: !option.available,
        onclick: () => sendAnswer(card, candidate.id, `/tray/candidates/${encodeURIComponent(candidate.id)}/answer`, { option: option.kind }),
      })));
    }
    answer.append(options);
    card.append(answer);
    if (state.refusals.has(candidate.id)) card.append(refusalBand(state.refusals.get(candidate.id)));
    return card;
  }

  // One step of "Your list": what to do, when it reminds in the daemon's words, where it
  // came from, its links and image, and "Done" and "Drop", answered at once as any card's option.
  function listCard(item) {
    const card = el('article', { class: 'card', 'data-step': item.id });
    const answer = el('div', { class: 'answer' });
    answer.append(el('p', { class: 'step', text: item.description }));
    if (item.when) answer.append(el('p', { class: 'when muted', text: item.when }));
    answer.append(sourceLine(item.sourceLine, null));
    answer.append(firstSeen(item.firstSeenLine));
    if (item.links.length > 0) answer.append(links(item.links));
    if (item.draft && draftLink(item.draft)) answer.append(draftLink(item.draft));
    if (item.image) answer.append(thumbnail(item.image));
    const options = el('div', { class: 'options' });
    for (const option of item.options) {
      options.append(el('div', { class: 'option' }, el('button', {
        type: 'button',
        text: option.label,
        disabled: !option.available,
        onclick: () => sendAnswer(card, item.id, `/tray/steps/${encodeURIComponent(item.id)}/answer`, { option: option.kind }),
      })));
    }
    answer.append(options);
    card.append(answer);
    if (state.refusals.has(item.id)) card.append(refusalBand(state.refusals.get(item.id)));
    return card;
  }

  // One answer since the last digest: what the card was about, the option taken in the
  // daemon's words, and "Undo", which the daemon carries out. An undo refused says why, the later answer it names included.
  function answeredCard(answer) {
    const card = el('article', { class: 'card answered', 'data-answer': answer.id, 'data-card': answer.cardId });
    card.append(el('p', { class: 'step', text: answer.title }));
    if (answer.image) card.append(thumbnail(answer.image));
    const undo = el('button', { type: 'button', text: 'Undo', onclick: () => undoAnswer(card, answer) });
    card.append(el('div', { class: 'confirmation' }, el('span', { class: 'taken', text: `✓ ${answer.taken}` }), undo));
    if (state.undoRefusals.has(answer.id)) {
      card.append(el('div', { class: 'refused' }, el('strong', { text: '⚠ Not undone: ' }), state.undoRefusals.get(answer.id)));
    }
    return card;
  }

  // The field behind "someone else's": whose the step is, then "Send". The daemon refuses an empty name and says so.
  function whoseRow(card, decision, step, option) {
    const name = el('input', { type: 'text', 'aria-label': 'Whose?' });
    const ok = el('button', { type: 'button', text: 'Send', disabled: true });
    name.addEventListener('input', () => {
      ok.disabled = name.value.trim().length === 0;
    });
    ok.addEventListener('click', () =>
      answerDecision(card, decision, [{ stepId: step.id, option: option.kind, person: name.value.trim() }]));
    return el('div', { class: 'whose', hidden: true }, el('span', { class: 'muted', text: 'Whose?' }), name, ok);
  }

  // A card's source line, a link to its page when the daemon gave an https one.
  function sourceLine(text, url) {
    const line = el('p', { class: 'source muted', title: text });
    line.append(url && LINKABLE.test(url) ? external(text, url) : text);
    return line;
  }

  // The PRs and work items a step names: a link each to its page when it is https, its text otherwise.
  function links(list) {
    return el('p', { class: 'links' }, ...list.map((link) => (LINKABLE.test(link.url) ? external(link.text, link.url) : el('span', { text: link.text }))));
  }

  // A meeting to set up: "Open the draft", Outlook on the web's draft in a new tab, as the daemon writes it. Opening it answers nothing; "Sent" does.
  function draftLink(draft) {
    return LINKABLE.test(draft.url) ? el('p', { class: 'draft' }, external(draft.text, draft.url)) : null;
  }

  // A page of the tracker, opened in a new tab that gets no hold on this one.
  function external(text, url) {
    return el('a', { href: url, target: '_blank', rel: 'noopener noreferrer', text });
  }

  // The image written down with a step, as the daemon names it: a thumbnail that opens the whole image in a new tab, read
  // through the tray API with the page's session.
  function thumbnail(image) {
    const url = `/tray/images/${encodeURIComponent(image)}`;
    return el('a', { href: url, target: '_blank', rel: 'noopener' }, el('img', { class: 'thumbnail', src: url, alt: '' }));
  }

  // When loom first saw what a card is about and how often it was pushed later, in the daemon's words.
  function firstSeen(text) {
    return text ? el('p', { class: 'first-seen muted', text }) : null;
  }

  function details(text) {
    return el('details', null, el('summary', { text: 'Details' }), el('p', { text }));
  }

  // The number box and the units beside "Postpone", as the daemon describes them.
  function postponeBox(postpone, disabled) {
    const amount = el('input', {
      type: 'number',
      'aria-label': 'How many',
      min: postpone.least,
      max: postpone.most,
      step: 1,
      value: postpone.amount,
      disabled,
    });
    const unit = el('select', { 'aria-label': 'Unit', disabled }, ...postpone.units.map((u) => el('option', { value: u.unit, text: u.label })));
    unit.value = postpone.unit;
    return { amount, unit };
  }

  // One step's answer: postpone carries the number and the unit of its box, another meeting the meeting it names; no other option carries anything.
  function stepAnswer(stepId, option, box, meeting) {
    if (meeting) return { stepId, option, meeting };
    if (option !== 'postpone' || !box) return { stepId, option };
    return { stepId, option, amount: Number(box.amount.value), unit: box.unit.value };
  }

  // "Merge" is offered with two or more candidates picked.
  function mergeable() {
    $('#merge').disabled = state.merging.size < 2;
  }

  // Merges the candidates picked, in the order Waiting shows them; the daemon keeps the one written first. Refused, the reason stays above Waiting until the next merge.
  async function merge() {
    const plans = (state.panel?.candidates ?? []).map((c) => c.id).filter((id) => state.merging.has(id));
    const refused = $('#merge-refused');
    refused.hidden = true;
    $('#merge').disabled = true;
    let response;
    try {
      response = await call('POST', '/tray/candidates/merge', { plans });
    } catch {
      refused.replaceChildren(el('strong', { text: '⚠ Not sent: ' }), 'loom does not answer. Try again when the page reads it again.');
      refused.hidden = false;
      mergeable();
      return;
    }

    if (response.status === 401) {
      signedOut();
      return;
    }

    if (!response.ok) {
      refused.replaceChildren(el('strong', { text: '⚠ Not sent: ' }), await reasonOf(response));
      refused.hidden = false;
      mergeable();
      return;
    }

    state.merging.clear();
    await read();
  }

  function refusalBand(reason) {
    return el('div', { class: 'refused' }, el('strong', { text: '⚠ Not sent: ' }), reason);
  }

  // ---- Answering ----

  function answerDecision(card, decision, answers) {
    sendAnswer(card, decision.id, `/tray/decisions/${encodeURIComponent(decision.id)}/answer`, { answers });
  }

  // An answer, to a decision, a candidate or a step of the list, is sent at once and its card leaves
  // its tab at once. Taken, the page reads the daemon again and the answer is in Answered; refused,
  // the card comes back with the reason.
  function sendAnswer(card, id, path, body) {
    state.refusals.delete(id);
    card.querySelector('.refused')?.remove();
    send(card, id, path, body, state.refusals);
    card.hidden = true;
    recountFolder(card);
  }

  // "Undo" on an answered card: the daemon puts back what the answer changed. Undone, the page reads
  // the daemon again and opens the tab where the card is back; refused, the answered card says why.
  function undoAnswer(card, answer) {
    state.undoRefusals.delete(answer.id);
    send(card, answer.id, `/tray/answers/${encodeURIComponent(answer.id)}/undo`, undefined, state.undoRefusals, () => {
      state.reveal = answer.cardId;
    });
  }

  // One click's request to the daemon: refused, its reason is kept by id in reasons for the next drawing; taken, taken()
  // runs, if given, before the page reads the daemon again.
  async function send(card, id, path, body, reasons, taken) {
    card.querySelectorAll('button, input, select').forEach((control) => {
      control.disabled = true;
    });
    state.pending.add(id);
    let response;
    try {
      response = await call('POST', path, body);
    } catch {
      reasons.set(id, 'loom does not answer. Try again when the page reads it again.');
      settle(id, false);
      return;
    }

    if (response.status === 401) {
      state.pending.delete(id);
      signedOut();
      return;
    }

    if (!response.ok) reasons.set(id, await reasonOf(response));
    else taken?.();
    settle(id, response.ok);
  }

  // "Later" on one decision defers it at once. The page reports no "later" for the noise log: it is not a
  // flyout.
  async function defer(card, decision) {
    card.querySelectorAll('button').forEach((button) => {
      button.disabled = true;
    });
    let response;
    try {
      response = await call('POST', `/tray/decisions/${encodeURIComponent(decision.id)}/defer`);
    } catch {
      state.refusals.set(decision.id, 'loom does not answer. Try again when the page reads it again.');
      redraw();
      return;
    }

    if (response.status === 401) {
      signedOut();
      return;
    }

    if (response.ok) {
      await read();
      return;
    }

    state.refusals.set(decision.id, await reasonOf(response));
    redraw();
  }

  // An answer or an undo is over. Once none is pending, the page reads the daemon again after one taken, and otherwise
  // draws what it last read, with the reason of the one not taken, and opens no tab for an undo taken meanwhile.
  function settle(id, taken) {
    state.pending.delete(id);
    if (state.pending.size > 0) return;
    if (taken) {
      read();
    } else {
      state.reveal = null;
      redraw();
    }
  }

  // ---- Writing something down ----

  // The line as the box holds it, and what was picked beside it.
  function captureBody() {
    return {
      text: $('#capture-line').value,
      quick: state.capture.quick,
      noReminder: state.capture.noReminder,
      meeting: state.capture.meeting,
      suggestion: state.capture.suggestion,
    };
  }

  // A suggestion handed to the box by the Suggestions tab: the box holds its text alone, the
  // cursor at its end, and saves the line with it; "Write it down" picks "No reminder" too. The line is read at once.
  function writeSuggestion(event) {
    const { id, text, noReminder } = event.detail ?? {};
    if (!id || typeof text !== 'string' || state.capture.saving) return;
    clearCapture(true);
    state.capture.suggestion = id;
    state.capture.noReminder = noReminder === true;
    const line = $('#capture-line');
    line.value = text;
    line.focus();
    line.setSelectionRange(text.length, text.length);
    previewCapture();
  }

  // The box reads the line again a moment after the last key; an empty line reads nothing. A meeting picked is forgotten:
  // the line changed, and the daemon's best guess for it comes back.
  function typed() {
    clearTimeout(state.capture.pause);
    state.capture.meeting = null;
    if ($('#capture-line').value.trim().length === 0) {
      clearCapture(false);
      return;
    }
    state.capture.pause = setTimeout(previewCapture, CAPTURE_PAUSE_MS);
  }

  // What the daemon reads in the line, drawn under it with its links, the quick times and "No reminder" when offered. An
  // answer older than the last one asked is not drawn.
  async function previewCapture() {
    clearTimeout(state.capture.pause);
    const body = captureBody();
    if (body.text.trim().length === 0) return;
    const asked = ++state.capture.asked;
    let response;
    try {
      response = await call('POST', '/tray/capture/preview', body);
    } catch {
      if (asked === state.capture.asked) captureRefused('loom does not answer. Try again when the page reads it again.');
      return;
    }

    if (asked !== state.capture.asked) return;
    if (response.status === 401) {
      signedOut();
      return;
    }

    if (!response.ok) {
      captureRefused(await reasonOf(response));
      return;
    }

    const preview = await response.json();
    if (asked !== state.capture.asked) return;
    $('#capture-refused').hidden = true;
    $('#capture-reading').textContent = preview.reading;
    const linked = $('#capture-links');
    linked.replaceChildren(...(preview.links.length > 0 ? links(preview.links).childNodes : []));
    linked.hidden = preview.links.length === 0;
    const draft = preview.draft ? draftLink(preview.draft) : null;
    const drafted = $('#capture-draft');
    drafted.replaceChildren(...(draft ? draft.childNodes : []));
    drafted.hidden = !draft;

    const buttons = preview.quickTimes.map((q) => el('button', {
      type: 'button',
      text: q.label,
      title: q.when,
      'aria-pressed': String(state.capture.quick === q.quick),
      onclick: () => pick(q.quick, false),
    }));
    if (preview.noReminder) {
      buttons.push(el('button', {
        type: 'button',
        text: preview.noReminder,
        'aria-pressed': String(state.capture.noReminder),
        onclick: () => pick(null, true),
      }));
    }
    $('#capture-quick').replaceChildren(...buttons);

    // The meetings found for a line that waits on a meeting with someone, as buttons under the reading, the one in use
    // pressed. Tab keeps its meaning here: a click picks one.
    const meetings = (preview.meetings ?? []).map((m) => el('button', {
      type: 'button',
      text: m.label,
      'aria-pressed': String(preview.meeting === m.id),
      onclick: () => pickMeeting(m.id),
    }));
    $('#capture-meetings').replaceChildren(...meetings);
    $('#capture-meetings').hidden = meetings.length === 0;
  }

  // A meeting picked among those offered; the line is read again at once, and the focus goes back to it.
  function pickMeeting(id) {
    state.capture.meeting = id;
    $('#capture-line').focus();
    previewCapture();
  }

  // A quick time, or "No reminder", picked or picked again to drop it; the line is read again at once.
  function pick(quick, noReminder) {
    const capture = state.capture;
    if (noReminder) {
      capture.noReminder = !capture.noReminder;
      capture.quick = null;
    } else {
      capture.quick = capture.quick === quick ? null : quick;
      capture.noReminder = false;
    }
    $('#capture-line').focus();
    previewCapture();
  }

  // An image pasted into the line: one per line, a second paste replacing the first, shown
  // beside the reading with an X that takes it away. A paste that holds text as well is text, pasted into the line as
  // before; the daemon decides what the image is from its bytes.
  function pasted(event) {
    const clipboard = event.clipboardData;
    if (state.capture.saving || !clipboard || clipboard.getData('text/plain').length > 0) return;
    const file = [...clipboard.files].find((f) => f.type.startsWith('image/'));
    if (!file) return;
    event.preventDefault();
    showImage(file);
  }

  function showImage(file) {
    const capture = state.capture;
    if (capture.imageUrl) URL.revokeObjectURL(capture.imageUrl);
    capture.image = file;
    capture.imageUrl = file ? URL.createObjectURL(file) : null;
    const box = $('#capture-image');
    if (!file) {
      box.replaceChildren();
      box.hidden = true;
      return;
    }

    const remove = el('button', {
      type: 'button',
      text: '×',
      'aria-label': 'Remove the image',
      title: 'Remove the image',
      onclick: () => {
        showImage(null);
        $('#capture-line').focus();
      },
    });
    box.replaceChildren(el('img', { src: capture.imageUrl, alt: '' }), remove);
    box.hidden = false;
  }

  // The image's bytes as base64, as the daemon takes them.
  function base64(file) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => resolve(String(reader.result).slice(String(reader.result).indexOf(',') + 1));
      reader.onerror = () => reject(reader.error);
      reader.readAsDataURL(file);
    });
  }

  // Enter saves the line as read, with the image pasted, if any; refused, the reason shows and the line and the image stay.
  // An empty line with an image is sent, so that the daemon says why it is not saved. Saved, the box empties and shows what
  // was saved with "Undo" for five seconds; "Undo" drops the step just made, so nothing is deleted, and tells the
  // daemon it is the box's undo, which is not an answer and never shows among the answered. Enter pressed
  // again while a save is on its way sends nothing: each save makes a new step, so a second one would save the line twice.
  // The box takes nothing new meanwhile, as the tray's does: it empties when the answer comes, and would lose it.
  async function saveCapture() {
    if (state.capture.saving) return;
    const line = $('#capture-line');
    state.capture.saving = true;
    line.readOnly = true;
    try {
      await sendCapture();
    } finally {
      state.capture.saving = false;
      line.readOnly = false;
    }
  }

  async function sendCapture() {
    const body = captureBody();
    const image = state.capture.image;
    if (body.text.trim().length === 0 && !image) return;
    clearTimeout(state.capture.pause);
    state.capture.asked += 1;
    if (image) body.image = { mediaType: image.type, data: await base64(image) };
    let response;
    try {
      response = await call('POST', '/tray/capture', body);
    } catch {
      captureRefused('loom does not answer. Try again when the page reads it again.');
      return;
    }

    if (response.status === 401) {
      signedOut();
      return;
    }

    if (!response.ok) {
      captureRefused(await reasonOf(response));
      return;
    }

    const saved = await response.json();
    clearCapture(true);
    const undo = el('button', { type: 'button', text: 'Undo' });
    const confirmation = $('#capture-saved');
    confirmation.replaceChildren(el('span', { class: 'taken', text: `✓ Saved: ${saved.reading}` }), undo);
    if (saved.remember) confirmation.append(rememberOffer(saved.remember));
    confirmation.hidden = false;
    clearTimeout(state.capture.saved);
    state.capture.saved = setTimeout(() => {
      confirmation.hidden = true;
    }, SAVED_MS);
    undo.addEventListener('click', async () => {
      clearTimeout(state.capture.saved);
      confirmation.hidden = true;
      try {
        const dropped = await call('POST', `/tray/steps/${encodeURIComponent(saved.step)}/answer`, { option: 'drop', undoCapture: true });
        if (dropped.status === 401) {
          signedOut();
          return;
        }
        if (!dropped.ok) captureRefused(await reasonOf(dropped));
      } catch {
        captureRefused('loom does not answer. Try again when the page reads it again.');
      }
      read();
    });
    read();
  }

  // The box's one offer to remember a name that is no alias yet as the attendee it matched, in the daemon's words: "Yes" adds the person, as the People tab would, and the offer goes; not clicking it adds
  // nothing.
  function rememberOffer(remember) {
    const offer = el('span', { class: 'remember' }, el('span', { text: ` ${remember.text} ` }));
    offer.append(el('button', {
      type: 'button',
      text: 'Yes',
      onclick: async () => {
        offer.remove();
        try {
          const added = await call('POST', '/tray/people', { alias: remember.alias, name: remember.name, address: remember.address });
          if (added.status === 401) {
            signedOut();
            return;
          }
          if (!added.ok) captureRefused(await reasonOf(added));
        } catch {
          captureRefused('loom does not answer. Try again when the page reads it again.');
        }
      },
    }));
    return offer;
  }

  function captureRefused(reason) {
    const refused = $('#capture-refused');
    refused.replaceChildren(el('strong', { text: '⚠ Not sent: ' }), reason);
    refused.hidden = false;
  }

  // Esc empties the box and forgets what was picked; after a save, the box empties the same way.
  function clearCapture(andLine) {
    clearTimeout(state.capture.pause);
    state.capture.asked += 1;
    state.capture.quick = null;
    state.capture.noReminder = false;
    state.capture.meeting = null;
    state.capture.suggestion = null;
    if (andLine) {
      $('#capture-line').value = '';
      showImage(null);
    }
    $('#capture-reading').textContent = '';
    $('#capture-links').replaceChildren();
    $('#capture-links').hidden = true;
    $('#capture-draft').replaceChildren();
    $('#capture-draft').hidden = true;
    $('#capture-quick').replaceChildren();
    $('#capture-meetings').replaceChildren();
    $('#capture-meetings').hidden = true;
    $('#capture-refused').hidden = true;
  }

  function captureKey(event) {
    if (event.key === 'Enter') {
      event.preventDefault();
      saveCapture();
    } else if (event.key === 'Escape') {
      event.preventDefault();
      clearCapture(true);
    }
  }

  // "n" anywhere but in a field reaches the box.
  function shortcut(event) {
    if (event.key !== 'n' || event.ctrlKey || event.metaKey || event.altKey || $('#panel').hidden) return;
    const target = event.target;
    if (target instanceof HTMLElement && (target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName))) return;
    event.preventDefault();
    $('#capture-line').focus();
  }

  // ---- Tabs ----

  // The tabs of the tab list that holds a tab: the panel's own, or the two of the Meetings tab (In memory, Missing), which
  // work as the panel's do.
  const tabsBeside = (tab) => [...(tab.closest('[role="tablist"]')?.querySelectorAll('[role="tab"]') ?? [])];

  // The panel's own tabs, Now to Meetings, which Settings takes the place of; never the Meetings tab's two, which keep
  // their state under it.
  const tabs = () => tabsBeside($('#tab-now'));

  // The tab's panel is the element its aria-controls names; the other tabs' panels of its list are hidden, and Settings
  // closes. A tab's own script reads its panel when it is selected (People, people.js; Meetings, meetings.js).
  function select(tab, focus) {
    closeSettings();
    for (const other of tabsBeside(tab)) {
      const selected = other === tab;
      other.setAttribute('aria-selected', String(selected));
      other.tabIndex = selected ? 0 : -1;
      const panel = document.getElementById(other.getAttribute('aria-controls') ?? '');
      if (panel) panel.hidden = !selected;
    }
    if (focus) tab.focus();
    tab.dispatchEvent(new CustomEvent('loom:selected'));
  }

  // Settings opens from its button at the top, in place of the tabs' panels, and no tab is selected meanwhile; settings.js
  // reads it each time. The button again, or a tab, closes it: the button goes back to the tab that was selected.
  function toggleSettings() {
    const button = $('#open-settings');
    if (button.getAttribute('aria-expanded') === 'true') {
      select(state.beforeSettings ?? $('#tab-now'), false);
      return;
    }

    const selected = tabs().find((tab) => tab.getAttribute('aria-selected') === 'true');
    if (selected) state.beforeSettings = selected;
    for (const tab of tabs()) {
      tab.setAttribute('aria-selected', 'false');
      const panel = document.getElementById(tab.getAttribute('aria-controls') ?? '');
      if (panel) panel.hidden = true;
    }
    $('#settings').hidden = false;
    button.setAttribute('aria-expanded', 'true');
    button.dispatchEvent(new CustomEvent('loom:selected'));
  }

  function closeSettings() {
    $('#settings').hidden = true;
    $('#open-settings').setAttribute('aria-expanded', 'false');
  }

  // The arrow keys move between tabs, wrapping round; Home and End go to the first and the last (WAI-ARIA tabs pattern).
  function onTabKey(event) {
    const all = tabsBeside(event.target);
    const at = all.indexOf(event.target);
    if (at < 0) return;
    let next = null;
    if (event.key === 'ArrowRight') next = all[(at + 1) % all.length];
    else if (event.key === 'ArrowLeft') next = all[(at - 1 + all.length) % all.length];
    else if (event.key === 'Home') next = all[0];
    else if (event.key === 'End') next = all[all.length - 1];
    if (!next) return;
    event.preventDefault();
    select(next, true);
  }

  // The tab the page opens on: the first of Now, Your list, Waiting and Deferred that holds something,
  // Now when none does.
  function openOn(panel) {
    const held = counts(panel);
    const first = ['now', 'list', 'waiting', 'deferred'].find((id) => held[id] > 0) ?? 'now';
    select($(`#tab-${first}`), false);
  }

  // The tab that holds the card of this id: a decision of Now or of Deferred, a step of Your list, a candidate of Waiting;
  // null when none does.
  function tabHolding(panel, id) {
    if ((panel.now?.decisions ?? []).some((d) => d.id === id)) return 'now';
    if ((panel.list ?? []).some((i) => i.id === id)) return 'list';
    if (panel.candidates.some((c) => c.id === id)) return 'waiting';
    if (panel.deferred.some((d) => d.id === id)) return 'deferred';
    return null;
  }

  // ---- Session ----

  function signedIn() {
    $('#sign-in').hidden = true;
    $('#panel').hidden = false;
    $('#sign-out').hidden = false;
    $('#open-settings').hidden = false;
    showNotificationChoice();
  }

  function signedOut() {
    $('#panel').hidden = true;
    $('#sign-out').hidden = true;
    $('#open-settings').hidden = true;
    closeSettings();
    $('#notifications').hidden = true;
    $('#sign-in').hidden = false;
    state.panel = null;
    state.text = null;
    state.opened = false;
    state.folderSettingRead = false;
    state.folderBoxesChanged.clear();
    state.folderView.clear();
  }

  async function signIn(event) {
    event.preventDefault();
    const field = $('#token');
    const error = $('#token-error');
    let response;
    try {
      response = await call('POST', '/panel/session', { token: field.value.trim() });
    } catch {
      error.textContent = 'loom does not answer.';
      return;
    }

    if (response.ok) {
      field.value = '';
      error.textContent = '';
      await read();
    } else if (response.status === 401) {
      error.textContent = "This is not loom's token.";
    } else {
      error.textContent = await reasonOf(response);
    }
  }

  async function signOut() {
    try {
      await call('DELETE', '/panel/session');
    } finally {
      signedOut();
    }
  }

  // Notifications are the user's choice, made in the browser: the page offers to ask for them while the browser has not
  // been told, and says when they are blocked.
  function showNotificationChoice() {
    const supported = 'Notification' in window;
    const permission = supported ? Notification.permission : 'denied';
    $('#notifications').hidden = permission === 'granted';
    $('#allow-notifications').hidden = permission !== 'default';
    $('#notifications-blocked').hidden = permission !== 'denied';
  }

  async function allowNotifications() {
    try {
      await Notification.requestPermission();
    } finally {
      showNotificationChoice();
    }
  }

  // ---- Start ----

  $('#token-form').addEventListener('submit', signIn);
  $('#sign-out').addEventListener('click', signOut);
  $('#open-settings').addEventListener('click', toggleSettings);
  $('#allow-notifications').addEventListener('click', allowNotifications);
  $('#merge').addEventListener('click', merge);
  for (const tab of CARD_TABS) {
    const box = $(`#folder-view-${tab}`);
    box.addEventListener('change', () => folderViewChanged(tab, box.checked));
  }
  document.addEventListener('loom:settings-saved', settingsSaved);
  // Something added outside the box, a transcript from its form (transcript.js), is read at once.
  document.addEventListener('loom:changed', () => read());
  document.addEventListener('loom:write-suggestion', writeSuggestion);
  for (const tab of document.querySelectorAll('[role="tab"]')) tab.addEventListener('click', () => select(tab, false));
  for (const list of document.querySelectorAll('[role="tablist"]')) list.addEventListener('keydown', onTabKey);
  $('#capture-line').addEventListener('input', typed);
  $('#capture-line').addEventListener('keydown', captureKey);
  $('#capture-line').addEventListener('paste', pasted);
  document.addEventListener('keydown', shortcut);
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') read();
  });
  setInterval(read, READ_EVERY_MS);
  read();
})();
