(function (global) {
  'use strict';

  const STORAGE_TOKEN_KEY = 'ticketflow_auth_token';
  const STORAGE_USER_KEY = 'ticketflow_auth_user';
  const WEEKDAYS_VI = ['Chủ nhật', 'Thứ 2', 'Thứ 3', 'Thứ 4', 'Thứ 5', 'Thứ 6', 'Thứ 7'];

  const STATUS_API = Object.freeze({
    OK: 'Confirmed',
    WAIT: 'Pending',
    FAIL: 'Rejected'
  });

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

  function formatVnd(amount) {
    const num = Math.round(Number(amount || 0));
    return `${num.toLocaleString('vi-VN')}đ`;
  }

  function formatDateTime(isoString) {
    if (!isoString) return '—';
    const date = new Date(isoString);
    if (Number.isNaN(date.getTime())) return '—';
    return date.toLocaleString('vi-VN', {
      year: 'numeric',
      month: '2-digit',
      day: '2-digit',
      hour: '2-digit',
      minute: '2-digit',
      hour12: false
    });
  }

  function formatEventDateParts(isoString) {
    const date = new Date(isoString);
    if (Number.isNaN(date.getTime())) {
      return { day: '--', month: 'THG --', weekday: '—', time: '--:--', dateText: '—', full: '—' };
    }
    const day = String(date.getDate()).padStart(2, '0');
    const monthNum = String(date.getMonth() + 1).padStart(2, '0');
    const year = date.getFullYear();
    const weekday = WEEKDAYS_VI[date.getDay()] || '';
    const time = date.toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit', hour12: false });
    const dateText = `${weekday}, ${day}/${monthNum}/${year}`;
    return {
      day,
      month: `Tháng ${monthNum}`,
      shortMonth: `THG ${monthNum}`,
      weekday,
      time,
      dateText,
      full: `${dateText} • ${time}`
    };
  }

  function toLocalDateTimeInputValue(isoString) {
    const date = isoString ? new Date(isoString) : new Date(Date.now() + 14 * 86400000);
    if (Number.isNaN(date.getTime())) return '';
    const offset = date.getTimezoneOffset();
    const localDate = new Date(date.getTime() - offset * 60000);
    return localDate.toISOString().slice(0, 16);
  }

  function getStatusMeta(status) {
    if (status === STATUS_API.OK) {
      return {
        state: 'ok',
        label: 'Đã xác nhận',
        badgeClass: 'bg-emerald-50 text-emerald-700 border border-emerald-200',
        dotClass: 'bg-emerald-500',
        stripeClass: 'from-emerald-500 to-teal-500'
      };
    }
    if (status === STATUS_API.FAIL) {
      return {
        state: 'fail',
        label: 'Đã hủy / Hết vé',
        badgeClass: 'bg-rose-50 text-rose-700 border border-rose-200',
        dotClass: 'bg-rose-500',
        stripeClass: 'from-rose-500 to-orange-500'
      };
    }
    return {
      state: 'wait',
      label: 'Đang xử lý',
      badgeClass: 'bg-amber-50 text-amber-700 border border-amber-200',
      dotClass: 'bg-amber-500',
      stripeClass: 'from-amber-400 to-orange-500'
    };
  }

  function isOrderOk(status) {
    return status === STATUS_API.OK;
  }

  function isOrderWait(status) {
    return status === STATUS_API.WAIT;
  }

  function isOrderFail(status) {
    return status === STATUS_API.FAIL;
  }

  function getEventAvailabilityMeta(ev) {
    if (!ev || ev.availableTickets <= 0) {
      return {
        soldOut: true,
        label: 'Hết vé',
        badgeClass: 'bg-rose-600/95 text-white border border-rose-300/40',
        pillClass: 'bg-rose-50 text-rose-700 border border-rose-200',
        barClass: 'bg-rose-500'
      };
    }
    if (ev.availableTickets <= 6) {
      return {
        soldOut: false,
        label: `Sắp hết (${ev.availableTickets} vé)`,
        badgeClass: 'bg-amber-500/95 text-white border border-amber-200/40',
        pillClass: 'bg-amber-50 text-amber-700 border border-amber-200',
        barClass: 'bg-amber-500'
      };
    }
    return {
      soldOut: false,
      label: 'Còn vé',
      badgeClass: 'bg-emerald-600/95 text-white border border-emerald-200/40',
      pillClass: 'bg-emerald-50 text-emerald-700 border border-emerald-200',
      barClass: 'bg-emerald-500'
    };
  }

  function getZoneStyle(zoneName, price) {
    const z = String(zoneName || '').toLowerCase();
    if (z.includes('svip')) {
      return {
        chip: 'bg-fuchsia-100 text-fuchsia-800 border-fuchsia-300',
        seatAvail: 'bg-fuchsia-50 border-fuchsia-400 text-fuchsia-800 hover:bg-fuchsia-100',
        dot: 'bg-fuchsia-500'
      };
    }
    if (z.includes('vip') || z.includes('hàng đầu')) {
      return {
        chip: 'bg-amber-100 text-amber-800 border-amber-300',
        seatAvail: 'bg-amber-50 border-amber-400 text-amber-800 hover:bg-amber-100',
        dot: 'bg-amber-500'
      };
    }
    if (z.includes('hạng a') || z.includes('tiêu chuẩn') || z.includes('người lớn')) {
      return {
        chip: 'bg-indigo-100 text-indigo-800 border-indigo-300',
        seatAvail: 'bg-indigo-50 border-indigo-400 text-indigo-800 hover:bg-indigo-100',
        dot: 'bg-indigo-500'
      };
    }
    return {
      chip: 'bg-emerald-100 text-emerald-800 border-emerald-300',
      seatAvail: 'bg-emerald-50 border-emerald-400 text-emerald-800 hover:bg-emerald-100',
      dot: 'bg-emerald-500'
    };
  }

  function getToastContainer() {
    let container = document.getElementById('ticketflow-toast-container');
    if (!container) {
      container = document.createElement('div');
      container.id = 'ticketflow-toast-container';
      container.className = 'fixed top-20 right-4 z-[80] flex flex-col gap-2 max-w-sm w-full pointer-events-none px-4 sm:px-0';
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
      info: 'bg-slate-900 text-white border-emerald-400/60'
    };
    const dotPalette = {
      success: 'bg-emerald-400',
      error: 'bg-rose-400',
      warn: 'bg-amber-400',
      info: 'bg-sky-400'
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

  async function copyToClipboard(text, label = 'nội dung') {
    if (!text) return false;
    try {
      await navigator.clipboard.writeText(String(text));
      showToast(`Đã sao chép ${label}`, 'success', 2200);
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
      if (copied) showToast(`Đã sao chép ${label}`, 'success', 2200);
      return copied;
    }
  }

  function getAuthToken() {
    try {
      return global.localStorage.getItem(STORAGE_TOKEN_KEY) || '';
    } catch {
      return '';
    }
  }

  function getCurrentUser() {
    try {
      const raw = global.localStorage.getItem(STORAGE_USER_KEY);
      if (!raw) return null;
      return JSON.parse(raw);
    } catch {
      return null;
    }
  }

  function setAuthSession(token, user) {
    try {
      if (token) global.localStorage.setItem(STORAGE_TOKEN_KEY, token);
      if (user) global.localStorage.setItem(STORAGE_USER_KEY, JSON.stringify(user));
    } catch {
      // Ignore storage failures
    }
  }

  function clearAuthSession() {
    try {
      global.localStorage.removeItem(STORAGE_TOKEN_KEY);
      global.localStorage.removeItem(STORAGE_USER_KEY);
    } catch {
      // Ignore storage failures
    }
  }

  async function apiRequest(url, options = {}) {
    const {
      method = 'GET',
      body = undefined,
      headers = {},
      allowErrorStatus = false
    } = options;

    const mergedHeaders = {
      Accept: 'application/json',
      ...headers
    };

    const token = getAuthToken();
    if (token && !mergedHeaders.Authorization) {
      mergedHeaders.Authorization = `Bearer ${token}`;
    }

    const fetchOptions = {
      method,
      headers: mergedHeaders
    };

    if (body !== undefined) {
      mergedHeaders['Content-Type'] = mergedHeaders['Content-Type'] || 'application/json';
      fetchOptions.body = typeof body === 'string' ? body : JSON.stringify(body);
    }

    const res = await fetch(url, fetchOptions);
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
      const errMessage = (data && (data.message || data.detail || data.title)) || `Không thể kết nối (mã ${res.status})`;
      const error = new Error(errMessage);
      error.status = res.status;
      error.data = data;
      throw error;
    }

    return {
      ok: res.ok,
      status: res.status,
      data
    };
  }

  function connectLiveUpdates({ onBookingUpdated, onEventSeatsUpdated } = {}) {
    const hubLib = global.signalR;
    if (!hubLib || typeof hubLib.HubConnectionBuilder !== 'function') {
      return null;
    }

    const connection = new hubLib.HubConnectionBuilder()
      .withUrl('/realtime/tickets')
      .withAutomaticReconnect([0, 1500, 3000, 5000])
      .configureLogging(hubLib.LogLevel.None)
      .build();

    if (typeof onBookingUpdated === 'function') {
      connection.on('BookingUpdated', onBookingUpdated);
    }
    if (typeof onEventSeatsUpdated === 'function') {
      connection.on('EventSeatsUpdated', onEventSeatsUpdated);
    }

    connection.start().catch(() => {
      // Silent fallback if realtime socket cannot establish immediately
    });

    return connection;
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
      'Mã đơn',
      'Khách hàng',
      'Email',
      'Sự kiện',
      'Ghế đã chọn',
      'Số lượng',
      'Tạm tính (VNĐ)',
      'Giảm giá (VNĐ)',
      'Tổng thanh toán (VNĐ)',
      'Mã ưu đãi',
      'Phương thức thanh toán',
      'Trạng thái thanh toán',
      'Trạng thái đơn',
      'Ghi chú',
      'Thời gian đặt'
    ];

    const rows = (bookings || []).map((b) => {
      const meta = getStatusMeta(b.status);
      return [
        b.bookingId,
        b.customerName || b.userId,
        b.customerEmail || '',
        b.eventName || '',
        b.seatCodes || `${b.quantity} vé`,
        b.quantity,
        b.subtotalAmount || 0,
        b.discountAmount || 0,
        b.totalAmount || 0,
        b.couponCode || '',
        b.paymentMethod || 'VietQR',
        b.paymentStatus === 'Paid' ? 'Đã thanh toán' : 'Chưa thanh toán',
        meta.label,
        b.note || '',
        formatDateTime(b.updatedAt || b.createdAt)
      ].map(csvEscape).join(',');
    });

    const csvContent = '\uFEFF' + [headers.join(','), ...rows].join('\r\n');
    const blob = new Blob([csvContent], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = filename || `don-dat-ve-${new Date().toISOString().slice(0, 10)}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  }

  function wrapCanvasText(ctx, text, x, y, maxWidth, lineHeight, maxLines = 2) {
    const words = String(text || '').split(/\s+/);
    let line = '';
    let linesDrawn = 0;

    for (let i = 0; i < words.length; i++) {
      const testLine = line ? `${line} ${words[i]}` : words[i];
      if (ctx.measureText(testLine).width > maxWidth && line) {
        ctx.fillText(line, x, y + linesDrawn * lineHeight);
        linesDrawn++;
        line = words[i];
        if (linesDrawn >= maxLines) return y + linesDrawn * lineHeight;
      } else {
        line = testLine;
      }
    }
    if (line && linesDrawn < maxLines) {
      ctx.fillText(line, x, y + linesDrawn * lineHeight);
      linesDrawn++;
    }
    return y + linesDrawn * lineHeight;
  }

  function downloadTicketImage(booking, qrContainer) {
    const canvasSource = qrContainer ? qrContainer.querySelector('canvas') : null;
    const imgSource = qrContainer ? qrContainer.querySelector('img') : null;

    const outCanvas = document.createElement('canvas');
    outCanvas.width = 760;
    outCanvas.height = 980;
    const ctx = outCanvas.getContext('2d');
    if (!ctx) return;

    // Background card
    ctx.fillStyle = '#f8fafc';
    ctx.fillRect(0, 0, outCanvas.width, outCanvas.height);

    ctx.fillStyle = '#ffffff';
    ctx.beginPath();
    ctx.roundRect(30, 30, 700, 920, 28);
    ctx.fill();
    ctx.strokeStyle = '#e2e8f0';
    ctx.lineWidth = 2;
    ctx.stroke();

    // Header gradient
    const grad = ctx.createLinearGradient(30, 30, 730, 210);
    grad.addColorStop(0, '#059669');
    grad.addColorStop(1, '#0d9488');
    ctx.fillStyle = grad;
    ctx.beginPath();
    ctx.roundRect(30, 30, 700, 195, [28, 28, 0, 0]);
    ctx.fill();

    ctx.fillStyle = 'rgba(255,255,255,0.85)';
    ctx.font = 'bold 18px Inter, Arial, sans-serif';
    ctx.fillText('VÉ ĐIỆN TỬ • TICKETFLOW', 64, 78);

    ctx.fillStyle = '#ffffff';
    ctx.font = 'bold 30px Inter, Arial, sans-serif';
    wrapCanvasText(ctx, booking.eventName || 'Sự kiện TicketFlow', 64, 125, 630, 38, 2);

    // QR section
    ctx.fillStyle = '#f8fafc';
    ctx.beginPath();
    ctx.roundRect(230, 255, 300, 300, 20);
    ctx.fill();
    ctx.strokeStyle = '#cbd5e1';
    ctx.lineWidth = 2;
    ctx.setLineDash([8, 6]);
    ctx.stroke();
    ctx.setLineDash([]);

    if (canvasSource) {
      ctx.drawImage(canvasSource, 270, 285, 220, 220);
    } else if (imgSource && imgSource.complete) {
      ctx.drawImage(imgSource, 270, 285, 220, 220);
    }

    ctx.fillStyle = '#475569';
    ctx.font = '600 15px monospace';
    ctx.textAlign = 'center';
    ctx.fillText(`MÃ VÉ: ${String(booking.bookingId).toUpperCase()}`, 380, 535);
    ctx.textAlign = 'left';

    // Details grid
    const dateParts = formatEventDateParts(booking.eventDate);
    const rows = [
      ['Khách hàng', booking.customerName || booking.userId || 'Khách hàng TicketFlow'],
      ['Vị trí ghế', booking.seatCodes || `${booking.quantity} vé`],
      ['Thời gian diễn ra', booking.eventDate && booking.eventDate !== '0001-01-01T00:00:00' ? dateParts.full : formatDateTime(booking.updatedAt || booking.createdAt)],
      ['Địa điểm', booking.eventVenue || 'Theo thông tin sự kiện'],
      ['Tổng thanh toán', formatVnd(booking.totalAmount)],
      ['Phương thức', booking.paymentMethod || 'VietQR']
    ];

    let curY = 610;
    rows.forEach(([label, value]) => {
      ctx.fillStyle = '#64748b';
      ctx.font = '600 16px Inter, Arial, sans-serif';
      ctx.fillText(label, 64, curY);

      ctx.fillStyle = '#0f172a';
      ctx.font = 'bold 18px Inter, Arial, sans-serif';
      wrapCanvasText(ctx, value, 260, curY, 430, 24, 2);
      curY += 54;
    });

    const dataUrl = outCanvas.toDataURL('image/png');
    const a = document.createElement('a');
    a.href = dataUrl;
    a.download = `ve-dien-tu-${String(booking.bookingId).slice(0, 8)}.png`;
    document.body.appendChild(a);
    a.click();
    a.remove();
  }

  global.TicketFlow = {
    STATUS_API,
    escapeHtml,
    generateUuid,
    formatVnd,
    formatDateTime,
    formatEventDateParts,
    toLocalDateTimeInputValue,
    getStatusMeta,
    isOrderOk,
    isOrderWait,
    isOrderFail,
    getEventAvailabilityMeta,
    getZoneStyle,
    showToast,
    copyToClipboard,
    getAuthToken,
    getCurrentUser,
    setAuthSession,
    clearAuthSession,
    apiRequest,
    submitOrderRequest: function (payload, checkoutToken) {
      return apiRequest('/bookings', {
        method: 'POST',
        headers: checkoutToken ? { 'Idempotency-Key': checkoutToken } : {},
        body: payload
      });
    },
    connectLiveUpdates,
    exportBookingsToCsv,
    downloadTicketImage
  };
})(window);
