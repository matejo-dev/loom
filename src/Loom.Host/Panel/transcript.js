// The panel's form for a meeting's transcript: opened by
// "Paste a transcript" in the Meetings tab, its subject, start, end, attendees (one name per line) and text
// sent to POST /tray/transcripts, the command MCP calls. The start and the end are what a date-and-time field
// gives, with no offset: the daemon reads them in the user's zone. "Paste it" on a missing transcript (meetings.js) opens it
// filled with the meeting and sends the meeting's event with it, so that the meeting is linked to the event and the watch
// stops. Added, the form is cleared and the page reads the daemon again, so that the candidate made from
// the meeting shows; refused, the daemon's reason shows and the fields keep what was typed.
// The page's own words here: "Paste a transcript", "Subject", "Start", "End", "Attendees", "One name per line",
// "Transcript", "Add", the line naming the meeting added and "loom does not answer.".
'use strict';

(() => {
  const $ = (selector) => document.querySelector(selector);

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

  // Opened by its own button, the form is a transcript given by hand: no event is sent with it.
  function toggle() {
    const form = $('#transcript-form');
    form.hidden = !form.hidden;
    $('#transcript-open').setAttribute('aria-expanded', String(!form.hidden));
    if (!form.hidden) {
      delete form.dataset.event;
      $('#transcript-subject').focus();
    }
  }

  // "Paste it" on a missing transcript: the form opened and filled with the meeting, its event kept for the send; the
  // transcript itself is the user's to paste.
  function paste(event) {
    const meeting = event.detail;
    const form = $('#transcript-form');
    form.reset();
    form.elements.subject.value = meeting.subject ?? '';
    form.elements.start.value = meeting.start ?? '';
    form.elements.end.value = meeting.end ?? '';
    form.elements.attendees.value = (meeting.attendees ?? []).join('\n');
    form.dataset.event = meeting.event;
    form.hidden = false;
    $('#transcript-open').setAttribute('aria-expanded', 'true');
    show('#transcript-refused', null);
    show('#transcript-added', null);
    form.elements.text.focus();
  }

  async function add(event) {
    event.preventDefault();
    const form = $('#transcript-form');
    const subject = form.elements.subject.value;
    const body = {
      text: form.elements.text.value,
      subject,
      start: form.elements.start.value,
      attendees: form.elements.attendees.value.split('\n').map((name) => name.trim()).filter((name) => name.length > 0),
    };
    if (form.elements.end.value.length > 0) body.end = form.elements.end.value;
    const linked = form.dataset.event;
    if (linked) body.event = linked;
    show('#transcript-added', null);

    let response;
    try {
      response = await fetch('/tray/transcripts', {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      });
    } catch {
      show('#transcript-refused', 'loom does not answer.');
      return;
    }
    if (response.status === 401) {
      // Signed out meanwhile: the page starts again, on the token field.
      window.location.reload();
      return;
    }
    if (!response.ok) {
      show('#transcript-refused', await reasonOf(response));
      return;
    }

    const added = await response.json();
    form.reset();
    delete form.dataset.event;
    show('#transcript-refused', null);
    const passages = added.passages === 1 ? '1 passage' : `${added.passages} passages`;
    show('#transcript-added', `Added the meeting "${subject.trim()}", ${passages}.`);
    document.dispatchEvent(new CustomEvent('loom:changed'));
    document.dispatchEvent(new CustomEvent('loom:transcript-added', { detail: { event: linked ?? null } }));
  }

  $('#transcript-open').addEventListener('click', toggle);
  $('#transcript-form').addEventListener('submit', add);
  document.addEventListener('loom:paste-transcript', paste);
})();
