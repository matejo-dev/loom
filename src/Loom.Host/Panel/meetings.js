// The panel's Meetings tab: read when the tab is
// selected (GET /tray/meetings, what list_meetings answers). Two tabs of its own, switched as the panel's tabs are
// (panel.js): "In memory", the one it opens on, holds the search box and the meetings loom keeps; "Missing", with its count,
// holds the meetings whose transcript is missing, "Dismiss all" and the paste and file forms.
// A missing row gives its subject, its start as the cards write a time, its attendees, "Paste it", "Give a file" and "Skip".
// "Paste it" opens the paste form of transcript.js filled with the meeting, "Give a file" the file form of transcript-file.js;
// "Skip" sends the meeting's event to POST /tray/transcripts/skip, the
// command MCP calls. A row answered leaves the list at once; every reason for a refusal is the daemon's.
// "Dismiss all" asks first, in the page ("Skip the 2 missing transcripts?", "Yes", "Cancel"); "Yes" sends the events of the
// rows shown to POST /tray/transcripts/skip-all, a command of the panel alone, which skips them at once: a transcript gone
// missing since the page last read is not among them and stays, and one answered elsewhere meanwhile is passed over.
// A missing row also gives what the other transcript source answered: "Take it from Fireflies" (or "from Teams") when it has the meeting, which sends the event to
// POST /tray/transcripts/fetch, the command fetch_transcript calls; "Fireflies has none" (or "Teams has none") when it has
// not; nothing when it was not asked or could not answer.
// A row of either list gives its attendees, the first three then "+N" for the others, nothing when it has none. A meeting in
// memory also gives how many decisions it holds ("1 decision", "2 decisions"), none when it holds none, as a button that
// opens and closes their texts under the row: read once, at the first opening, through GET /tray/meetings/{id}, what
// get_meeting answers; a refusal shows in the tab's band.
// The watches' times come in the user's zone (list_meetings gives them so), so the page writes their wall-clock part as it is
// and never converts it with the browser's zone.
// The search box at the top of In memory sends its words to
// GET /tray/meetings/search, what search_meetings answers, with no LLM call: the meetings found latest first, each with its
// subject, its start as the cards write a time and its decisions, then its passages with their speaker, offset and text, a
// passage shown as the context of one found marked so. Each search replaces the last; the page never calls recall.
// Under the box, the words one letter apart from a term that the search also looked for: "Also searched: matias (for mathias)", hidden when the answer lists none.
// The page's own words here: the tab's name and line, "In memory", "Missing", "No meeting yet.", "No transcript missing.",
// "Dismiss all", "Skip the", "missing transcript", "missing transcripts", "Yes", "Cancel", "Paste it",
// "Give a file", "Skip", "Take it from", "has none", "Teams", "Fireflies", "from Teams", "from Fireflies", "from a file", "pasted",
// "passage", "passages", "decision", "decisions", "Search meetings", "Search", "Nothing found", "Decisions",
// "Also searched:", "for" and "loom does not answer.".
'use strict';

(() => {
  const DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
  const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

  const state = {
    // The number of the last read asked, so that an older answer is not drawn over a newer one.
    asked: 0,
    // The number of the last search asked, so that an older answer is not drawn over a newer one.
    searched: 0,
    // The events answered on this page and not yet gone from a read: their rows stay off the list.
    answered: new Set(),
    // The decisions' texts of the meetings in memory read so far, by meeting id, and the meetings whose decisions are open:
    // a row drawn again keeps them.
    decisions: new Map(),
    open: new Set(),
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
    const band = $('#meetings-refused');
    band.textContent = reason ?? '';
    band.hidden = !reason;
  }

  // The wall-clock part of a time the daemon wrote with its offset, "2026-11-04T10:00": what a date-and-time field takes.
  const wallClock = (text) => (typeof text === 'string' ? text.slice(0, 16) : '');

  // A time as the cards write one, "Wed 4 Nov, 10:00", from its wall-clock part.
  function when(text) {
    const match = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(text ?? '');
    if (!match) return '';
    const [, year, month, day, hour, minute] = match;
    const weekday = new Date(Date.UTC(Number(year), Number(month) - 1, Number(day))).getUTCDay();
    return `${DAYS[weekday]} ${Number(day)} ${MONTHS[Number(month) - 1]}, ${hour}:${minute}`;
  }

  // ---- Reading ----

  // A read that follows a refusal keeps the refusal's reason in the band; any other read clears it.
  async function load(keepRefusal = false) {
    const mine = ++state.asked;
    let response;
    try {
      response = await fetch('/tray/meetings', { credentials: 'same-origin', cache: 'no-store' });
    } catch {
      refused('loom does not answer.');
      return;
    }
    if (response.status === 401) {
      window.location.reload();
      return;
    }
    if (!response.ok) {
      refused(await reasonOf(response));
      return;
    }
    const answer = await response.json();
    if (mine !== state.asked) return;
    if (!keepRefusal) refused(null);
    const missing = (answer.watches ?? []).filter((w) => w.state === 'missing');
    for (const event of [...state.answered]) {
      if (!missing.some((w) => w.event === event)) state.answered.delete(event);
    }
    draw(missing, answer.meetings ?? []);
  }

  // ---- Drawing ----

  function draw(missing, meetings) {
    const shown = missing.filter((w) => !state.answered.has(w.event));
    $('#meetings-missing').replaceChildren(...shown.map(missingRow));
    missingCount();
    for (const id of [...state.open]) {
      if (!meetings.some((m) => m.id === id && m.decisions > 0)) state.open.delete(id);
    }
    $('#meetings-list').replaceChildren(...meetings.map(meetingRow));
    $('#meetings-empty').hidden = meetings.length > 0;
  }

  // The Missing tab's count, its line for none and "Dismiss all", from the rows on the list; a question of "Dismiss all"
  // still open says the new count, or goes with the last row.
  function missingCount() {
    const count = $('#meetings-missing').children.length;
    $('#tab-meetings-missing .count').textContent = count > 0 ? `${count}` : '';
    $('#meetings-missing-empty').hidden = count > 0;
    $('#meetings-dismiss').hidden = count === 0;
    $('#meetings-dismiss-question').textContent =
      count === 1 ? 'Skip the 1 missing transcript?' : `Skip the ${count} missing transcripts?`;
    if (count === 0) closeQuestion();
  }

  // The attendees as a row gives them: the first three, then "+N" for the others; empty for none.
  function people(names) {
    const all = names ?? [];
    const more = all.length > 3 ? ` +${all.length - 3}` : '';
    return `${all.slice(0, 3).join(', ')}${more}`;
  }

  const attendees = (names) => (people(names) ? el('span', { class: 'muted attendees', text: people(names) }) : null);

  // The source a missing watch has not tried, in words: the one it is not on.
  const otherOf = (watch) => (watch.source === 'fireflies' ? 'Teams' : 'Fireflies');

  function missingRow(watch) {
    const other = otherOf(watch);
    return el(
      'li',
      { class: 'meeting', 'data-event': watch.event },
      el('span', { class: 'subject', text: watch.subject }),
      el('span', { class: 'muted', text: when(watch.start) }),
      attendees(watch.attendees),
      watch.otherAnswer === 'none' ? el('span', { class: 'muted', text: `${other} has none` }) : null,
      el('button', { type: 'button', text: 'Paste it', onclick: () => paste(watch) }),
      el('button', { type: 'button', text: 'Give a file', onclick: () => give(watch) }),
      watch.otherAnswer === 'has_it'
        ? el('button', { type: 'button', text: `Take it from ${other}`, onclick: () => answer(watch.event, '/tray/transcripts/fetch') })
        : null,
      el('button', { type: 'button', text: 'Skip', onclick: () => answer(watch.event, '/tray/transcripts/skip') }),
    );
  }

  const ORIGINS = { teams: 'from Teams', fireflies: 'from Fireflies', file: 'from a file' };

  function meetingRow(meeting) {
    const passages = meeting.passages === 1 ? '1 passage' : `${meeting.passages} passages`;
    const origin = ORIGINS[meeting.origin] ?? meeting.origin;
    const row = el(
      'li',
      { class: 'meeting', 'data-meeting': meeting.id },
      el('span', { class: 'subject', text: meeting.subject }),
      el('span', { class: 'muted', text: `${when(meeting.start)} · ${origin} · ${passages}` }),
      attendees(meeting.attendees),
    );
    if (meeting.decisions > 0) {
      const list = el('ul', { class: 'decisions', id: `meeting-decisions-${meeting.id}`, hidden: true });
      const toggle = el('button', {
        type: 'button',
        'aria-expanded': 'false',
        'aria-controls': list.id,
        text: meeting.decisions === 1 ? '1 decision' : `${meeting.decisions} decisions`,
        onclick: () => toggleDecisions(meeting.id, toggle, list),
      });
      row.append(toggle, list);
      if (state.open.has(meeting.id) && state.decisions.has(meeting.id)) showDecisions(meeting.id, toggle, list);
    }
    return row;
  }

  // The decisions' texts under a meeting's row, from what was read.
  function showDecisions(id, toggle, list) {
    list.replaceChildren(...state.decisions.get(id).map((text) => el('li', { text })));
    list.hidden = false;
    toggle.setAttribute('aria-expanded', 'true');
    state.open.add(id);
  }

  // A click on a meeting's decisions: open, read first when they were never read, or closed.
  async function toggleDecisions(id, toggle, list) {
    if (toggle.getAttribute('aria-expanded') === 'true') {
      list.hidden = true;
      toggle.setAttribute('aria-expanded', 'false');
      state.open.delete(id);
      return;
    }
    if (!state.decisions.has(id)) {
      let response;
      try {
        response = await fetch(`/tray/meetings/${encodeURIComponent(id)}`, { credentials: 'same-origin', cache: 'no-store' });
      } catch {
        refused('loom does not answer.');
        return;
      }
      if (response.status === 401) {
        window.location.reload();
        return;
      }
      if (!response.ok) {
        refused(await reasonOf(response));
        return;
      }
      const detail = await response.json();
      state.decisions.set(id, (detail.decisions ?? []).map((d) => d.text));
    }
    refused(null);
    showDecisions(id, toggle, list);
  }

  // ---- Answers ----

  // The meeting of a missing transcript, as the forms take it: its wall-clock times, its event to link.
  const meetingOf = (watch) => ({
    event: watch.event,
    subject: watch.subject,
    start: wallClock(watch.start),
    end: wallClock(watch.end),
    attendees: watch.attendees ?? [],
  });

  // The paste form, filled with the meeting, linked to its event (transcript.js).
  function paste(watch) {
    document.dispatchEvent(new CustomEvent('loom:paste-transcript', { detail: meetingOf(watch) }));
  }

  // The file form, filled with the meeting, linked to its event (transcript-file.js).
  function give(watch) {
    document.dispatchEvent(new CustomEvent('loom:give-transcript-file', { detail: meetingOf(watch) }));
  }

  // "Skip" or "Take it from": the row leaves the list at once; a refusal brings it back with the daemon's reason.
  async function answer(event, route) {
    state.answered.add(event);
    $('#meetings-missing').querySelector(`li[data-event="${CSS.escape(event)}"]`)?.remove();
    missingCount();
    let response;
    try {
      response = await fetch(route, {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ event }),
      });
    } catch {
      state.answered.delete(event);
      refused('loom does not answer.');
      await load(true);
      return;
    }
    if (response.status === 401) {
      window.location.reload();
      return;
    }
    if (!response.ok) {
      state.answered.delete(event);
      refused(await reasonOf(response));
      await load(true);
      return;
    }
    await load();
  }

  // A transcript added with the event of a missing one answers it: its row leaves the list, and the meeting joins the list
  // of those in memory.
  function added(event) {
    const answered = event.detail?.event;
    if (answered) {
      state.answered.add(answered);
      $('#meetings-missing').querySelector(`li[data-event="${CSS.escape(answered)}"]`)?.remove();
      missingCount();
    }
    load();
  }

  // ---- Dismiss all ----

  // "Dismiss all" asks first, with how many it skips (missingCount writes the question).
  function askDismiss() {
    $('#meetings-dismiss-all').hidden = true;
    $('#meetings-dismiss-confirm').hidden = false;
    $('#meetings-dismiss-yes').focus();
  }

  function closeQuestion() {
    $('#meetings-dismiss-confirm').hidden = true;
    $('#meetings-dismiss-all').hidden = false;
  }

  // "Yes": the rows shown leave the list at once and their events are sent; a refusal brings them back with the daemon's
  // reason.
  async function dismissAll() {
    const events = [...$('#meetings-missing').children].map((row) => row.dataset.event);
    for (const event of events) state.answered.add(event);
    $('#meetings-missing').replaceChildren();
    missingCount();
    let response;
    try {
      response = await fetch('/tray/transcripts/skip-all', {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ events }),
      });
    } catch {
      for (const event of events) state.answered.delete(event);
      refused('loom does not answer.');
      await load(true);
      return;
    }
    if (response.status === 401) {
      window.location.reload();
      return;
    }
    if (!response.ok) {
      for (const event of events) state.answered.delete(event);
      refused(await reasonOf(response));
      await load(true);
      return;
    }
    await load();
  }

  // ---- Search ----

  // A passage's offset, which the daemon writes as a time span ("00:01:05", "1.02:00:00" past a day), as "01:05", or
  // "1:02:05" past the hour; empty for a passage of plain lines, which has none.
  function offsetOf(text) {
    const match = /^(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})/.exec(text ?? '');
    if (!match) return '';
    const [, days, hours, minutes, seconds] = match;
    const h = Number(days ?? 0) * 24 + Number(hours);
    return h > 0 ? `${h}:${minutes}:${seconds}` : `${minutes}:${seconds}`;
  }

  async function search(event) {
    event.preventDefault();
    const query = $('#meetings-query').value;
    const mine = ++state.searched;
    let response;
    try {
      response = await fetch(`/tray/meetings/search?q=${encodeURIComponent(query)}`, { credentials: 'same-origin', cache: 'no-store' });
    } catch {
      refused('loom does not answer.');
      return;
    }
    if (response.status === 401) {
      window.location.reload();
      return;
    }
    if (!response.ok) {
      refused(await reasonOf(response));
      return;
    }
    const answer = await response.json();
    if (mine !== state.searched) return;
    refused(null);
    drawVariants(answer.variants ?? []);
    drawFound(answer.meetings ?? []);
  }

  // Each term's words joined by ", " then " (for <term>)", the terms joined by "; ", in the answer's order.
  function drawVariants(variants) {
    const line = $('#meetings-variants');
    line.hidden = variants.length === 0;
    line.textContent = variants.length === 0
      ? ''
      : `Also searched: ${variants.map((v) => `${(v.words ?? []).join(', ')} (for ${v.term})`).join('; ')}`;
  }

  function drawFound(meetings) {
    const found = $('#meetings-found');
    if (meetings.length === 0) {
      found.replaceChildren(el('p', { class: 'muted', text: 'Nothing found' }));
      return;
    }
    found.replaceChildren(...meetings.map(foundMeeting));
  }

  function foundMeeting(meeting) {
    const decisions = meeting.decisions ?? [];
    return el(
      'article',
      { class: 'found', 'data-meeting': meeting.id },
      el(
        'p',
        null,
        el('span', { class: 'subject', text: meeting.subject }),
        ' ',
        el('span', { class: 'muted', text: when(meeting.start) }),
      ),
      decisions.length === 0
        ? null
        : el('div', { class: 'decisions' }, el('span', { class: 'muted', text: 'Decisions' }), el('ul', null, ...decisions.map((d) => el('li', { text: d.text })))),
      el('ul', { class: 'passages' }, ...(meeting.passages ?? []).map(foundPassage)),
    );
  }

  function foundPassage(passage) {
    const offset = offsetOf(passage.offset);
    return el(
      'li',
      { class: passage.context ? 'passage context' : 'passage', 'data-passage': passage.number },
      el('span', { class: 'speaker', text: passage.speaker }),
      offset ? el('span', { class: 'muted', text: offset }) : null,
      el('span', { class: 'text', text: passage.text }),
    );
  }

  // ---- Start ----

  $('#meetings-search').addEventListener('submit', search);
  $('#meetings-dismiss-all').addEventListener('click', askDismiss);
  $('#meetings-dismiss-yes').addEventListener('click', dismissAll);
  $('#meetings-dismiss-cancel').addEventListener('click', () => {
    closeQuestion();
    $('#meetings-dismiss-all').focus();
  });
  $('#tab-meetings').addEventListener('loom:selected', () => load());
  document.addEventListener('loom:transcript-added', added);
})();
