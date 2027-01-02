'use strict';

// One set of line icons on a 16 px grid. The stroke width comes from CSS
// (--icon-stroke): thin on Windows, heavier on macOS, as in each system.
// Component marks are 32 px tiles drawn with solid shapes.
window.HUB_ICONS = {
  check: '<path d="M3 8.5 6.5 12 13 4.5"/>',
  update: '<path d="M8 2.5v8M4.5 7.5 8 11l3.5-3.5M3 13.5h10"/>',
  refresh: '<path d="M13 8a5 5 0 1 1-1.6-3.7M13 2.5v3h-3"/>',
  settings: '<path d="M6.69 3.28L6.92 1.69L9.08 1.69L9.31 3.28L10.42 3.74L11.69 2.77L13.23 4.31L12.26 5.58L12.72 6.69L14.31 6.92L14.31 9.08L12.72 9.31L12.26 10.42L13.23 11.69L11.69 13.23L10.42 12.26L9.31 12.72L9.08 14.31L6.92 14.31L6.69 12.72L5.58 12.26L4.31 13.23L2.77 11.69L3.74 10.42L3.28 9.31L1.69 9.08L1.69 6.92L3.28 6.69L3.74 5.58L2.77 4.31L4.31 2.77L5.58 3.74Z"/><circle cx="8" cy="8" r="2.1"/>',
  more: '<path class="solid" d="M2.6 8a1.1 1.1 0 1 0 2.2 0 1.1 1.1 0 0 0-2.2 0M6.9 8a1.1 1.1 0 1 0 2.2 0 1.1 1.1 0 0 0-2.2 0M11.2 8a1.1 1.1 0 1 0 2.2 0 1.1 1.1 0 0 0-2.2 0"/>',
  chevron: '<path d="m4 6 4 4 4-4"/>',
  chevronRight: '<path d="m6 3.8 4.2 4.2L6 12.2"/>',
  updown: '<path d="m5 6.2 3-3 3 3M5 9.8l3 3 3-3"/>',
  back: '<path d="M13 8H3M7.2 3.8 3 8l4.2 4.2"/>',
  close: '<path d="m3.5 3.5 9 9M12.5 3.5l-9 9"/>',
  error: '<path d="M5.2 2h5.6L14 5.2v5.6L10.8 14H5.2L2 10.8V5.2z"/><path d="M8 5v3.6M8 11v.1"/>',
  warning: '<path d="M8 2.2 14.3 13.3H1.7z"/><path d="M8 6.4v3.2M8 11.5v.1"/>',
  info: '<rect x="2" y="2" width="12" height="12" rx="3"/><path d="M8 7.3v3.7M8 5v.1"/>',
  browser: '<rect x="1.8" y="2.8" width="12.4" height="10.4" rx="1.8"/><path d="M1.8 6h12.4M4 4.4h.1M5.8 4.4h.1"/>',
  offline: '<path d="M2 6.2a9 9 0 0 1 3.4-2M14 6.2a9 9 0 0 0-5.6-2.6M4.3 8.9a5.6 5.6 0 0 1 2.3-1.3M11.7 8.9l-.6-.5M8 12.2v.1M2.5 2.5l11 11"/>',
  folder: '<path d="M1.8 12.2V3.8h4.4l1.6 1.9h6.4v6.5z"/>',
  copy: '<rect x="5.3" y="5.3" width="8.2" height="8.2" rx="1.5"/><path d="M10.7 5.3V2.5H2.5v8.2h2.8"/>',
  eye: '<path d="M1.5 8S4 3.8 8 3.8 14.5 8 14.5 8 12 12.2 8 12.2 1.5 8 1.5 8Z"/><circle cx="8" cy="8" r="1.8"/>',
  eyeOff: '<path d="M6 4.1A6 6 0 0 1 8 3.8c4 0 6.5 4.2 6.5 4.2a12 12 0 0 1-1.9 2.3M4.2 5A12 12 0 0 0 1.5 8S4 12.2 8 12.2c1.2 0 2.2-.4 3.1-.9M2.5 2.5l11 11"/>',
  up: '<path d="M8 13V3M4 7l4-4 4 4"/>',
  down: '<path d="M8 3v10M4 9l4 4 4-4"/>',
  rollback: '<path d="M3 5.5h6.5a3.7 3.7 0 1 1 0 7.4H5M5.8 2.5 2.8 5.5l3 3"/>',
  grip: '<path class="solid" d="M5 3h1.8v1.8H5zM9.2 3H11v1.8H9.2zM5 7.1h1.8v1.8H5zM9.2 7.1H11v1.8H9.2zM5 11.2h1.8V13H5zM9.2 11.2H11V13H9.2z"/>',
  list: '<rect x="1.8" y="2.8" width="12.4" height="4" rx="1"/><rect x="1.8" y="9.2" width="12.4" height="4" rx="1"/>',
  help: '<rect x="2" y="2" width="12" height="12" rx="3"/><path d="M6.3 6.3a1.8 1.8 0 1 1 2.5 1.7c-.5.2-.8.5-.8 1.1M8 11.1v.1"/>',
};

// Marks of the components. Solid, 32 px grid, coloured by currentColor.
window.HUB_MARKS = {
  // A clapperboard, as on the icon of the extension (product id movielist).
  movielist: '<path d="M7 15.5h18a1.5 1.5 0 0 1 1.5 1.5v7a2 2 0 0 1-2 2h-17a2 2 0 0 1-2-2v-7A1.5 1.5 0 0 1 7 15.5Z"/><path d="M5.6 9.9 23.8 5a1.5 1.5 0 0 1 1.8 1l.7 2.6L6.6 14l-.9-2.3a1.5 1.5 0 0 1-.1-1.8Z"/><path class="cut" d="m10.3 8.9 2.3-.6.2 3.2-2.3.6zM15.7 7.4l2.3-.6.2 3.2-2.3.6zM21.1 6l2.3-.6.2 3.2-2.3.6z"/><path class="cut" d="m13.8 18 5 2.8-5 2.8z"/>',
  // Two cards, as on the icon of Binder.
  binder: '<path class="line" d="M15 7.2 23.3 6a1.8 1.8 0 0 1 2 1.5l1.7 12a1.8 1.8 0 0 1-1.5 2l-2.3.3"/><rect class="line" x="6.3" y="9" width="12.5" height="17" rx="2.2"/>',
  // A screen with a play sign.
  player: '<path d="M7 6.5h18a2.5 2.5 0 0 1 2.5 2.5v11a2.5 2.5 0 0 1-2.5 2.5H7A2.5 2.5 0 0 1 4.5 20V9A2.5 2.5 0 0 1 7 6.5Z"/><path d="M11 24.5h10v2H11z"/><path class="cut" d="m13.5 10.5 7 4-7 4z"/>',
  // The hub's own mark: two stacked plates.
  hub: '<rect class="accent" x="6" y="8" width="20" height="7" rx="1.5"/><rect x="6" y="17.5" width="20" height="7" rx="1.5"/>',
};
