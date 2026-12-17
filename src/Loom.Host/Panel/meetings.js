// The panel's Meetings tab: read when the tab is
// selected (GET /tray/meetings, what list_meetings answers), the meetings whose transcript is missing on top, each with its
// subject, its start as the cards write a time, "Paste it", "Give a file" and "Skip"; then the meetings loom keeps.
// "Paste it" opens the paste form of transcript.js filled with the meeting, "Give a file" the file form of transcript-file.js;
// "Skip" sends the meeting's event to POST /tray/transcripts/skip, the
// command MCP calls. A row answered leaves the list at once; every reason for a refusal is the daemon's.
// A missing row also gives what the other transcript source answered: "Take it from Fireflies" (or "from Teams") when it has the meeting, which sends the event to
// POST /tray/transcripts/fetch, the command fetch_transcript calls; "Fireflies has none" (or "Teams has none") when it has
// not; nothing when it was not asked or could not answer.
// The watches' times come in the user's zone (list_meetings gives them so), so the page writes their wall-clock part as it is
// and never converts it with the browser's zone.
// The search box at the top of the tab sends its words to
// GET /tray/meetings/search, what search_meetings answers, with no LLM call: the meetings found latest first, each with its
// subject, its start as the cards write a time and its decisions, then its passages with their speaker, offset and text, a
// passage shown as the context of one found marked so. Each search replaces the last; the page never calls recall.
// Under the box, the words one letter apart from a term that the search also looked for: "Also searched: matias (for mathias)", hidden when the answer lists none.
// The page's own words here: the tab's name and line, "Missing transcripts", "In memory", "No meeting yet.", "Paste it",
// "Give a file", "Skip", "Take it from", "has none", "Teams", "Fireflies", "from Teams", "from Fireflies", "from a file", "pasted",
// "passage", "passages", "Search meetings", "Search", "Nothing found", "Decisions",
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

  async function load() {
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
    refused(null);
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
    $('#meetings-missing-block').hidden = shown.length === 0;
    $('#meetings-list').replaceChildren(...meetings.map(meetingRow));
    $('#meetings-empty').hidden = meetings.length > 0;
  }

  // The source a missing watch has not tried, in words: the one it is not on.
  const otherOf = (watch) => (watch.source === 'fireflies' ? 'Teams' : 'Fireflies');

  function missingRow(watch) {
    const other = otherOf(watch);
    return el(
      'li',
      { class: 'meeting', 'data-event': watch.event },
      el('span', { class: 'subject', text: watch.subject }),
      el('span', { class: 'muted', text: when(watch.start) }),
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
    return el(
      'li',
      { class: 'meeting', 'data-meeting': meeting.id },
      el('span', { class: 'subject', text: meeting.subject }),
      el('span', { class: 'muted', text: `${when(meeting.start)} · ${origin} · ${passages}` }),
    );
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
    $('#meetings-missing-block').hidden = $('#meetings-missing').children.length === 0;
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
      await load();
      return;
    }
    if (response.status === 401) {
      window.location.reload();
      return;
    }
    if (!response.ok) {
      state.answered.delete(event);
      refused(await reasonOf(response));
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
      $('#meetings-missing-block').hidden = $('#meetings-missing').children.length === 0;
    }
    load();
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
  $('#tab-meetings').addEventListener('loom:selected', load);
  document.addEventListener('loom:transcript-added', added);
})();
