(function (global) {
  'use strict';

  const STORAGE_USER_KEY = 'ticketflow_current_user_id';

  const COVER_THEMES = [
    {
      gradient: 'from-indigo-600 via-violet-600 to-purple-700',
      tag: 'Tech Summit',
      accent: 'text-indigo-100 bg-indigo-500/30 border-indigo-300/30'
    },
    {
      gradient: 'from-rose-600 via-fuchsia-600 to-indigo-700',
      tag: 'Live Concert',
      accent: 'text-rose-100 bg-rose-500/30 border-rose-300/30'
    },
    {
      gradient: 'from-emerald-600 via-teal-600 to-cyan-700',
      tag: 'AI Workshop',
      accent: 'text-emerald-100 bg-emerald-500/30 border-emerald-300/30'
    },
    {
      gradient: 'from-amber-500 via-orange-600 to-rose-600',
      tag: 'Featured Event',
      accent: 'text-amber-100 bg-amber-500/30 border-amber-300/30'
    },
    {
      gradient: 'from-sky-600 via-blue-700 to-indigo-800',
      tag: 'Conference',
      accent: 'text-sky-100 bg-sky-500/30 border-sky-300/30'
    },
    {
      gradient: 'from-slate-800 via-violet-800 to-fuchsia-800',
      tag: 'Special Session',
      accent: 'text-violet-100 bg-violet-500/30 border-violet-300/30'
    }
  ];

  function escapeHtml(value) {
    if (value === null || value === undefined) return '';
    return String(value)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function generateUuid() {
    if (global.crypto && typeof global.crypto.randomUUID === 'function') {
      return global.crypto.randomUUID();
    }
    return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
      const r = (Math.random() * 16) | 0;
      const v = c === 'x' ? r : (r & 0x3) | 0x8;
      return v.toString(16);
    });
  }

  function formatDateTime(isoString) {
    if (!isoString) return '—';
    const date = new Date(isoString);
    if (Number.isNaN(date.getTime())) return escapeHtml(isoString);
    return date.toLocaleString('vi-VN', {
      year: 'numeric',
      month: '2-digit',
      day: '2-digit',
      hour: '2-digit',
      minute: '2-digit',
      second: '2-digit'
    });
  }

  function formatEventDateParts(isoString) {
    const date = new Date(isoString);
    if (Number.isNaN(date.getTime())) {
      return { day: '--', month: 'THG --', time: '--:--', full: '—' };
    }
    const day = String(date.getDate()).padStart(2, '0');
    const month = `THG ${String(date.getMonth() + 1).padStart(2, '0')}`;
    const time = date.toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit', hour12: false });
    const full = date.toLocaleString('vi-VN', {
      weekday: 'short',
      day: '2-digit',
      month: '2-digit',
      year: 'numeric',
      hour: '2-digit',
      minute: '2-digit',
      hour12: false
    });
    return { day, month, time, full };
  }

  function toLocalDateTimeInputValue(isoString) {
    const date = isoString ? new Date(isoString) : new Date(Date.now() + 7 * 86400000);
    if (Number.isNaN(date.getTime())) return '';
    const offset = date.getTimezoneOffset();
    const localDate = new Date(date.getTime() - offset * 60000);
    return localDate.toISOString().slice(0, 16);
  }

  function getStatusMeta(status) {
    switch (status) {
      case 'Confirmed':
        return {
          status: 'Confirmed',
          label: 'Confirmed',
          viLabel: 'Đã xác nhận',
          badgeClass: 'bg-emerald-50 text-emerald-700 border border-emerald-200',
          dotClass: 'bg-emerald-500',
          stripeClass: 'from-emerald-500 to-teal-500',
          boxClass: 'bg-emerald-50/80 border-emerald-200'
        };
      case 'Rejected':
        return {
          status: 'Rejected',
          label: 'Rejected',
          viLabel: 'Bị từ chối',
          badgeClass: 'bg-rose-50 text-rose-700 border border-rose-200',
          dotClass: 'bg-rose-500',
          stripeClass: 'from-rose-500 to-orange-500',
          boxClass: 'bg-rose-50/80 border-rose-200'
        };
      default:
        return {
          status: 'Pending',
          label: 'Pending',
          viLabel: 'Đang chờ xử lý',
          badgeClass: 'bg-amber-50 text-amber-700 border border-amber-200',
          dotClass: 'bg-amber-500',
          stripeClass: 'from-amber-400 to-orange-500',
          boxClass: 'bg-amber-50/80 border-amber-200'
        };
    }
  }

  function getEventAvailabilityMeta(ev) {
    if (ev.availableTickets <= 0) {
      return {
        label: 'Hết vé',
        badgeClass: 'bg-rose-500/90 text-white border border-rose-300/40',
        pillClass: 'bg-rose-50 text-rose-700 border border-rose-200',
        barClass: 'bg-rose-500'
      };
    }
    if (ev.availableTickets < 5) {
      return {
        label: `Sắp hết (${ev.availableTickets} vé)`,
        badgeClass: 'bg-amber-500/95 text-white border border-amber-200/40',
        pillClass: 'bg-amber-50 text-amber-700 border border-amber-200',
        barClass: 'bg-amber-500'
      };
    }
    return {
      label: 'Còn vé',
      badgeClass: 'bg-emerald-500/90 text-white border border-emerald-200/40',
      pillClass: 'bg-emerald-50 text-emerald-700 border border-emerald-200',
      barClass: 'bg-emerald-500'
    };
  }

  function getEventCoverTheme(ev) {
    const name = String(ev?.name || '').toLowerCase();
    if (name.includes('concert') || name.includes('symphony') || name.includes('nhạc') || name.includes('music')) {
      return COVER_THEMES[1];
    }
    if (name.includes('ai') || name.includes('workshop') || name.includes('lab')) {
      return COVER_THEMES[2];
    }
    if (name.includes('summit') || name.includes('cloud') || name.includes('distributed')) {
      return COVER_THEMES[0];
    }
    const idx = Math.abs(Number(ev?.id || 0)) % COVER_THEMES.length;
    return COVER_THEMES[idx];
  }

  function getToastContainer() {
    let container = document.getElementById('ticketflow-toast-container');
    if (!container) {
      container = document.createElement('div');
      container.id = 'ticketflow-toast-container';
      container.className = 'fixed top-20 right-4 z-50 flex flex-col gap-2 max-w-sm w-full pointer-events-none px-4 sm:px-0';
      document.body.appendChild(container);
    }
    return container;
  }

  function showToast(message, type = 'info', duration = 3500) {
    const container = getToastContainer();
    const palette = {
      success: 'bg-slate-900 text-white border-emerald-500/60',
      error: 'bg-slate-900 text-white border-rose-500/60',
      warn: 'bg-slate-900 text-white border-amber-500/60',
      info: 'bg-slate-900 text-white border-indigo-500/60'
    };
    const dotPalette = {
      success: 'bg-emerald-400',
      error: 'bg-rose-400',
      warn: 'bg-amber-400',
      info: 'bg-indigo-400'
    };

    const toast = document.createElement('div');
    toast.className = `pointer-events-auto flex items-center gap-2.5 px-4 py-3 rounded-xl border shadow-xl text-sm font-medium transition-all duration-200 opacity-0 translate-y-1 ${palette[type] || palette.info}`;
    toast.innerHTML = `<span class="w-2.5 h-2.5 rounded-full shrink-0 ${dotPalette[type] || dotPalette.info}"></span><span class="flex-1 leading-snug">${escapeHtml(message)}</span>`;

    container.appendChild(toast);
    requestAnimationFrame(() => {
      toast.classList.remove('opacity-0', 'translate-y-1');
    });

    setTimeout(() => {
      toast.classList.add('opacity-0', 'translate-y-1');
      setTimeout(() => toast.remove(), 220);
    }, duration);
  }

  async function copyToClipboard(text, label = 'mã') {
    if (!text) return false;
    try {
      await navigator.clipboard.writeText(String(text));
      showToast(`Đã sao chép ${label}: ${String(text).slice(0, 18)}${String(text).length > 18 ? '...' : ''}`, 'success', 2200);
      return true;
    } catch {
      const textarea = document.createElement('textarea');
      textarea.value = String(text);
      textarea.style.position = 'fixed';
      textarea.style.opacity = '0';
      document.body.appendChild(textarea);
      textarea.select();
      const copied = document.execCommand('copy');
      textarea.remove();
      if (copied) {
        showToast(`Đã sao chép ${label}`, 'success', 2200);
      } else {
        showToast('Không thể sao chép tự động, vui lòng copy thủ công.', 'warn');
      }
      return copied;
    }
  }

  async function apiRequest(url, options = {}) {
    const {
      method = 'GET',
      body = undefined,
      headers = {},
      correlationId = null,
      allowErrorStatus = false
    } = options;

    const reqCorrelationId = correlationId || generateUuid().replace(/-/g, '');
    const mergedHeaders = {
      Accept: 'application/json',
      'X-Correlation-Id': reqCorrelationId,
      ...headers
    };

    const fetchOptions = {
      method,
      headers: mergedHeaders
    };

    if (body !== undefined) {
      mergedHeaders['Content-Type'] = mergedHeaders['Content-Type'] || 'application/json';
      fetchOptions.body = typeof body === 'string' ? body : JSON.stringify(body);
    }

    const res = await fetch(url, fetchOptions);
    const respCorrelationId = res.headers.get('X-Correlation-Id') || reqCorrelationId;
    const text = await res.text();
    let data = null;
    if (text) {
      try {
        data = JSON.parse(text);
      } catch {
        data = { raw: text };
      }
    }

    if (!res.ok && !allowErrorStatus) {
      const errMessage = (data && (data.message || data.detail || data.title)) || `HTTP ${res.status}`;
      const error = new Error(errMessage);
      error.status = res.status;
      error.data = data;
      error.correlationId = respCorrelationId;
      throw error;
    }

    return {
      ok: res.ok,
      status: res.status,
      data,
      correlationId: respCorrelationId
    };
  }

  async function fetchHealthStatus() {
    try {
      const res = await apiRequest('/health', { allowErrorStatus: true });
      return {
        reachable: true,
        healthy: res.ok && res.data?.status === 'Healthy',
        httpStatus: res.status,
        data: res.data,
        correlationId: res.correlationId
      };
    } catch (err) {
      return {
        reachable: false,
        healthy: false,
        httpStatus: 0,
        data: {
          status: 'Unhealthy',
          database: 'Unhealthy',
          rabbitmq: 'Unhealthy',
          timestamp: new Date().toISOString(),
          details: { error: err.message }
        },
        error: err.message
      };
    }
  }

  function getCurrentUserId() {
    try {
      const saved = global.localStorage.getItem(STORAGE_USER_KEY);
      return saved && saved.trim() ? saved.trim() : 'user01';
    } catch {
      return 'user01';
    }
  }

  function setCurrentUserId(userId) {
    const clean = String(userId || '').trim() || 'user01';
    try {
      global.localStorage.setItem(STORAGE_USER_KEY, clean);
    } catch {
      // Ignore storage failures in private browsing
    }
    return clean;
  }

  function csvEscape(value) {
    const str = value === null || value === undefined ? '' : String(value);
    if (/[",\r\n]/.test(str)) {
      return `"${str.replace(/"/g, '""')}"`;
    }
    return str;
  }

  function exportBookingsToCsv(bookings, filename) {
    const headers = [
      'BookingId',
      'EventId',
      'EventName',
      'UserId',
      'Quantity',
      'Status',
      'ProcessedByWorker',
      'CorrelationId',
      'IdempotencyKey',
      'Note',
      'CreatedAt',
      'UpdatedAt'
    ];

    const rows = (bookings || []).map((b) => [
      b.bookingId,
      b.eventId,
      b.eventName,
      b.userId,
      b.quantity,
      b.status,
      b.processedByWorker || '',
      b.correlationId || '',
      b.idempotencyKey || '',
      b.note || '',
      b.createdAt || '',
      b.updatedAt || ''
    ].map(csvEscape).join(','));

    const csvContent = '\uFEFF' + [headers.join(','), ...rows].join('\r\n');
    const blob = new Blob([csvContent], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = filename || `bookings-${new Date().toISOString().slice(0, 10)}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  }

  global.TicketFlow = {
    escapeHtml,
    generateUuid,
    formatDateTime,
    formatEventDateParts,
    toLocalDateTimeInputValue,
    getStatusMeta,
    getEventAvailabilityMeta,
    getEventCoverTheme,
    showToast,
    copyToClipboard,
    apiRequest,
    fetchHealthStatus,
    getCurrentUserId,
    setCurrentUserId,
    exportBookingsToCsv
  };
})(window);
