'use strict';

const fs = require('node:fs');

// New ports have empty localStorage. Copy just dashboard choices across those
// origins. Never serialize the session, tab token, or arbitrary page storage.
const keys = new Set([
  'performanceMode', 'viberails.board.filters.v1', 'viberails.board.collapsedLanes.v1',
  'viberails.board.selected.v1', 'viberails.board.epics.v1', 'viberails.board.spelling.words.v1',
  'viberails.cliUpdates.updatedAt', 'viberails.projectHealth.fixAgent', 'viberails.scriptAgent.selection',
  'viberails.pythonWorkbench.terminalWidth', 'viberails.pythonWorkbench.terminalHeight',
  'viberails_history_sidebar_open', 'viberails_history_sidebar_seen',
  'viberails_terminal_theme', 'viberails_terminal_cursorColor', 'viberails_terminal_cursorShape',
  'viberails_terminal_webgl', 'viberails_terminal_resizeDebounce', 'viberails_terminal_fontSize',
  'viberails_terminal_autoReconnect', 'viberails_terminal_settingsSections', 'viberails_terminal_editor_nudge_seen'
]);

function choices(data) {
  return Object.fromEntries(Object.entries(data || {}).filter(([key, value]) =>
    keys.has(key) && typeof value === 'string' && value.length <= 128 * 1024));
}

class Preferences {
  constructor(file) {
    this.file = file;
    try {
      this.values = choices(JSON.parse(fs.readFileSync(file, 'utf8')));
      this.firstRun = false;
    } catch {
      this.values = {};
      this.firstRun = true;
    }
  }

  dashboardLoaded() {
    if (!this.firstRun) return;
    this.firstRun = false;
    this.write();
  }

  initial(project) {
    // A reload keeps this partition's own localStorage. Reapplying a snapshot
    // could undo unsaved choices, including a deliberately removed setting.
    if (project.known) return {};
    project.known = { ...this.values };
    return project.known;
  }

  save(project, data) {
    if (!project.known || !data || typeof data !== 'object') return;
    const current = choices(data);
    let changed = false;
    for (const key of keys) {
      // An inactive window must not overwrite changes made in another project.
      if (current[key] === project.known[key]) continue;
      if (key in current) this.values[key] = current[key];
      else delete this.values[key];
      changed = true;
    }
    project.known = current;
    if (changed) this.write();
  }

  write() {
    try {
      fs.writeFileSync(this.file + '.new', JSON.stringify(this.values), { mode: 0o600 });
      fs.renameSync(this.file + '.new', this.file);
    } catch {
      // A full disk or a locked settings file must not prevent shutdown.
      console.warn('VibeStudio could not save display settings.');
    }
  }
}

module.exports = { Preferences };
