// The panel's form for a meeting's transcript given as a file: a .vtt, .docx or .pdf,
// opened by "Add a file" beside "Paste a transcript" in the Meetings tab, or by "Give a file" on a missing transcript
// (meetings.js). Choosing a file sends it at once to POST /tray/transcripts/file/preview, which reads it and keeps nothing: the
// form says how many passages it reads and, opened by "Add a file", takes what the file proposes (its subject, start, end and
// attendees) for the user to confirm or correct; opened by "Give a file", it keeps the meeting it was filled with
// and sends that meeting's event with the file, so that the meeting is linked to it and the watch stops. Nothing is added until
// "Add", which sends the file and the fields to POST /tray/transcripts/file, the command add_transcript_file runs.
// The times are what a date-and-time field gives, with no offset: the daemon reads them in the user's zone, and gives the
// proposal's start in that zone, whose wall-clock part the page writes as it is. Added, the form is cleared and the page reads
// the daemon again; refused, the daemon's reason shows and the fields keep what they hold.
// The page's own words here: "Add a file", "File", "Subject", "Start", "End", "Attendees", "One name per line", "Add", the
// line saying how many passages a file reads, "Choose a file first.", the line naming the meeting added and
// "loom does not answer.".
'use strict';

(() => {
  const $ = (selector) => document.querySelector(selector);

  // The number of the last file read asked, so that an older answer is not drawn over a newer one.
  let asked = 0;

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

  function show(id, text) {
    const line = $(id);
    line.textContent = text ?? '';
    line.hidden = !text;
  }

  const passagesOf = (count) => (count === 1 ? '1 passage' : `${count} passages`);

  // The wall-clock part of a time the daemon wrote with its offset, "2026-11-04T10:00": what a date-and-time field takes.
  const wallClock = (text) => (typeof text === 'string' ? text.slice(0, 16) : '');

  function clear(form) {
    form.reset();
    delete form.dataset.event;
    asked++;
    show('#transcript-file-read', null);
    show('#transcript-file-refused', null);
  }

  // Opened by its own button, the form is a file given by hand: no event, and the file's proposal fills it.
  function toggle() {
    const form = $('#transcript-file-form');
    form.hidden = !form.hidden;
    $('#transcript-file-open').setAttribute('aria-expanded', String(!form.hidden));
    if (!form.hidden) {
      clear(form);
      show('#transcript-file-added', null);
      form.elements.file.focus();
    }
  }

  // "Give a file" on a missing transcript: the form filled with the meeting, its event kept for the send; the file is the
  // user's to choose, and changes none of the meeting's fields.
  function give(event) {
    const meeting = event.detail;
    const form = $('#transcript-file-form');
    clear(form);
    form.elements.subject.value = meeting.subject ?? '';
    form.elements.start.value = meeting.start ?? '';
    form.elements.end.value = meeting.end ?? '';
    form.elements.attendees.value = (meeting.attendees ?? []).join('\n');
    form.dataset.event = meeting.event;
    form.hidden = false;
    $('#transcript-file-open').setAttribute('aria-expanded', 'true');
    show('#transcript-file-added', null);
    form.elements.file.focus();
  }

  // The file read by the daemon as soon as it is chosen: what it reads, and, for a file given by hand, what it proposes.
  async function read() {
    const form = $('#transcript-file-form');
    const file = form.elements.file.files[0];
    show('#transcript-file-read', null);
    show('#transcript-file-refused', null);
    show('#transcript-file-added', null);
    if (!file) return;
    const mine = ++asked;
    const body = new FormData();
    body.append('file', file, file.name);

    let response;
    try {
      response = await fetch('/tray/transcripts/file/preview', { method: 'POST', credentials: 'same-origin', cache: 'no-store', body });
    } catch {
      if (mine === asked) show('#transcript-file-refused', 'loom does not answer.');
      return;
    }
    if (response.status === 401) {
      window.location.reload();
      return;
    }
    if (mine !== asked) return;
    if (!response.ok) {
      show('#transcript-file-refused', await reasonOf(response));
      return;
    }

    const proposal = await response.json();
    if (mine !== asked) return;
    show('#transcript-file-read', `${file.name}: ${passagesOf(proposal.passages)}.`);
    if (form.dataset.event) return;
    form.elements.subject.value = proposal.subject ?? '';
    form.elements.start.value = wallClock(proposal.start);
    form.elements.end.value = wallClock(proposal.end);
    form.elements.attendees.value = (proposal.attendees ?? []).join('\n');
  }

  async function add(event) {
    event.preventDefault();
    const form = $('#transcript-file-form');
    const file = form.elements.file.files[0];
    show('#transcript-file-added', null);
    if (!file) {
      show('#transcript-file-refused', 'Choose a file first.');
      return;
    }

    const subject = form.elements.subject.value;
    const body = new FormData();
    body.append('file', file, file.name);
    body.append('subject', subject);
    body.append('start', form.elements.start.value);
    if (form.elements.end.value.length > 0) body.append('end', form.elements.end.value);
    for (const name of form.elements.attendees.value.split('\n').map((n) => n.trim()).filter((n) => n.length > 0)) {
      body.append('attendees', name);
    }
    const linked = form.dataset.event;
    if (linked) body.append('event', linked);

    let response;
    try {
      response = await fetch('/tray/transcripts/file', { method: 'POST', credentials: 'same-origin', cache: 'no-store', body });
    } catch {
      show('#transcript-file-refused', 'loom does not answer.');
      return;
    }
    if (response.status === 401) {
      window.location.reload();
      return;
    }
    if (!response.ok) {
      show('#transcript-file-refused', await reasonOf(response));
      return;
    }

    const added = await response.json();
    clear(form);
    show('#transcript-file-added', `Added the meeting "${subject.trim()}", ${passagesOf(added.passages)}.`);
    document.dispatchEvent(new CustomEvent('loom:changed'));
    document.dispatchEvent(new CustomEvent('loom:transcript-added', { detail: { event: linked ?? null } }));
  }

  $('#transcript-file-open').addEventListener('click', toggle);
  $('#transcript-file-form').addEventListener('submit', add);
  $('#transcript-file-form').elements.file.addEventListener('change', read);
  document.addEventListener('loom:give-transcript-file', give);
})();
