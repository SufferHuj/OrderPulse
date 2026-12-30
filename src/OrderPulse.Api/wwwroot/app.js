const state = {
  mode: "login",
  accessToken: null,
  refreshToken: null,
  user: null,
  products: [],
  orders: [],
  cart: new Map(),
  hubConnection: null
};

const els = {
  authSection: document.getElementById("auth-section"),
  workspaceSection: document.getElementById("workspace-section"),
  userBar: document.getElementById("user-bar"),
  currentUserInfo: document.getElementById("current-user-info"),
  realtimeIndicator: document.getElementById("realtime-indicator"),
  logoutBtn: document.getElementById("logout-btn"),
  tabLogin: document.getElementById("tab-login"),
  tabRegister: document.getElementById("tab-register"),
  authForm: document.getElementById("auth-form"),
  emailInput: document.getElementById("email-input"),
  passwordInput: document.getElementById("password-input"),
  authError: document.getElementById("auth-error"),
  loginSubmit: document.getElementById("login-submit"),
  globalFeedback: document.getElementById("global-feedback"),
  catalogList: document.getElementById("catalog-list"),
  refreshCatalogBtn: document.getElementById("refresh-catalog-btn"),
  cartItemsLabel: document.getElementById("cart-items-label"),
  autoFulfillToggle: document.getElementById("auto-fulfill-toggle"),
  clearCartBtn: document.getElementById("clear-cart-btn"),
  checkoutSubmit: document.getElementById("checkout-submit"),
  ordersList: document.getElementById("orders-list"),
  adminPanel: document.getElementById("admin-panel"),
  createProductForm: document.getElementById("create-product-form"),
  adminStockList: document.getElementById("admin-stock-list")
};

function setAuthMode(mode) {
  state.mode = mode;
  els.tabLogin.classList.toggle("active", mode === "login");
  els.tabRegister.classList.toggle("active", mode === "register");
  els.loginSubmit.textContent = mode === "login" ? "Sign In" : "Create Account & Sign In";
  hideAuthError();
}

function showAuthError(message) {
  els.authError.textContent = message;
  els.authError.hidden = false;
}

function hideAuthError() {
  els.authError.textContent = "";
  els.authError.hidden = true;
}

function showFeedback(message, isError = false) {
  els.globalFeedback.textContent = message;
  els.globalFeedback.className = isError ? "alert alert-error" : "alert alert-info";
  els.globalFeedback.hidden = false;
}

function hideFeedback() {
  els.globalFeedback.hidden = true;
  els.globalFeedback.textContent = "";
}

async function apiRequest(path, options = {}) {
  const headers = new Headers(options.headers || {});
  if (!headers.has("Content-Type") && options.body) {
    headers.set("Content-Type", "application/json");
  }
  if (state.accessToken) {
    headers.set("Authorization", `Bearer ${state.accessToken}`);
  }

  const response = await fetch(path, {
    ...options,
    headers
  });

  if (response.status === 204) {
    return null;
  }

  let data = null;
  const text = await response.text();
  if (text) {
    try {
      data = JSON.parse(text);
    } catch {
      data = null;
    }
  }

  if (!response.ok) {
    const detail = (data && (data.detail || data.title)) || `Request failed (${response.status})`;
    const error = new Error(detail);
    error.status = response.status;
    error.errorCode = data && data.error_code;
    throw error;
  }

  return data;
}

async function handleAuthSubmit(event) {
  event.preventDefault();
  hideAuthError();

  const email = els.emailInput.value.trim();
  const password = els.passwordInput.value;

  if (!email || !password) {
    showAuthError("Email and password are required.");
    return;
  }

  els.loginSubmit.disabled = true;
  try {
    if (state.mode === "register") {
      await apiRequest("/api/v1/auth/register", {
        method: "POST",
        body: JSON.stringify({ email, password })
      });
    }

    const tokens = await apiRequest("/api/v1/auth/login", {
      method: "POST",
      body: JSON.stringify({ email, password })
    });

    state.accessToken = tokens.access_token;
    state.refreshToken = tokens.refresh_token;
    state.user = tokens.user;
    els.passwordInput.value = "";

    await enterWorkspace();
  } catch (err) {
    showAuthError(err.message || "Authentication failed.");
  } finally {
    els.loginSubmit.disabled = false;
  }
}

async function enterWorkspace() {
  els.authSection.hidden = true;
  els.workspaceSection.hidden = false;
  els.userBar.hidden = false;
  hideFeedback();

  els.currentUserInfo.textContent = `${state.user.email} (${state.user.role})`;

  const isPrivileged = state.user.role === "Operator" || state.user.role === "Admin";
  els.adminPanel.hidden = !isPrivileged;
  els.createProductForm.hidden = state.user.role !== "Admin";

  await Promise.all([loadProducts(), loadOrders()]);
  await connectSignalR();
}

async function logout() {
  try {
    if (state.accessToken) {
      await apiRequest("/api/v1/auth/logout", {
        method: "POST",
        body: JSON.stringify({ refresh_token: state.refreshToken })
      });
    }
  } catch {
    // Ignore logout network failure on client teardown.
  }

  if (state.hubConnection) {
    try {
      await state.hubConnection.stop();
    } catch {
      // Ignore SignalR stop error.
    }
    state.hubConnection = null;
  }

  state.accessToken = null;
  state.refreshToken = null;
  state.user = null;
  state.products = [];
  state.orders = [];
  state.cart.clear();

  els.workspaceSection.hidden = true;
  els.userBar.hidden = true;
  els.adminPanel.hidden = true;
  els.createProductForm.hidden = true;
  els.authSection.hidden = false;
  setRealtimeBadge(false);
  updateCartUi();
}

async function connectSignalR() {
  if (!window.signalR || !state.accessToken) {
    return;
  }

  if (state.hubConnection) {
    await state.hubConnection.stop();
  }

  const connection = new window.signalR.HubConnectionBuilder()
    .withUrl("/hubs/orders", {
      accessTokenFactory: () => state.accessToken || ""
    })
    .withAutomaticReconnect()
    .configureLogging(window.signalR.LogLevel.None)
    .build();

  connection.on("OrderCreated", (evt) => {
    upsertOrderFromEvent(evt);
  });

  connection.on("OrderStatusChanged", (evt) => {
    const existing = state.orders.find((o) => o.id === evt.order_id);
    if (existing) {
      existing.status = evt.new_status;
      existing.updated_at = evt.updated_at;
      renderOrders();
    } else {
      loadOrders().catch(() => {});
    }
  });

  connection.on("StockUpdated", (evt) => {
    const prod = state.products.find((p) => p.id === evt.product_id || p.sku === evt.sku);
    if (prod) {
      prod.stock_total = evt.stock_total;
      prod.stock_available = evt.stock_available;
      prod.stock_reserved = evt.stock_reserved;
      renderCatalog();
      renderAdminStockList();
    } else {
      loadProducts().catch(() => {});
    }
  });

  connection.onreconnected(() => {
    setRealtimeBadge(true);
    Promise.all([loadProducts(), loadOrders()]).catch(() => {});
  });
  connection.onclose(() => setRealtimeBadge(false));

  try {
    await connection.start();
    state.hubConnection = connection;
    setRealtimeBadge(true);
  } catch {
    state.hubConnection = null;
    setRealtimeBadge(false);
  }
}

function setRealtimeBadge(connected) {
  els.realtimeIndicator.textContent = connected ? "Live" : "Offline";
  els.realtimeIndicator.className = connected ? "badge badge-Shipped" : "badge badge-neutral";
}

function upsertOrderFromEvent(evt) {
  const existing = state.orders.find((o) => o.id === evt.order_id);
  if (existing) {
    existing.status = evt.status;
    existing.updated_at = evt.updated_at;
  } else {
    state.orders.unshift({
      id: evt.order_id,
      user_id: evt.user_id,
      status: evt.status,
      currency: evt.currency,
      total_amount: evt.total_amount,
      auto_fulfill: evt.auto_fulfill,
      created_at: evt.created_at,
      updated_at: evt.updated_at,
      items: evt.items || []
    });
  }
  renderOrders();
}

async function loadProducts() {
  const products = await apiRequest("/api/v1/products?limit=100");
  state.products = products || [];
  renderCatalog();
  renderAdminStockList();
}

async function loadOrders() {
  const orders = await apiRequest("/api/v1/orders?limit=50");
  state.orders = orders || [];
  renderOrders();
}

function renderCatalog() {
  els.catalogList.replaceChildren();
  if (state.products.length === 0) {
    const empty = document.createElement("p");
    empty.className = "product-meta";
    empty.textContent = "No active products in catalog.";
    els.catalogList.appendChild(empty);
    return;
  }

  for (const product of state.products) {
    const card = document.createElement("div");
    card.className = "product-card";
    card.dataset.testid = `product-card-${product.sku}`;

    const info = document.createElement("div");
    const title = document.createElement("strong");
    title.textContent = `${product.name} (${product.sku})`;

    const meta = document.createElement("div");
    meta.className = "product-meta";
    const priceSpan = document.createElement("span");
    priceSpan.textContent = `${Number(product.price).toFixed(2)} ${product.currency} • Available: `;

    const availSpan = document.createElement("strong");
    availSpan.dataset.testid = `product-available-${product.sku}`;
    availSpan.textContent = String(product.stock_available);

    meta.append(priceSpan, availSpan);
    info.append(title, meta);

    const addBtn = document.createElement("button");
    addBtn.type = "button";
    addBtn.className = "btn btn-secondary";
    addBtn.dataset.testid = `add-to-cart-${product.sku}`;
    const inCart = state.cart.get(product.id) || 0;
    addBtn.disabled = product.stock_available <= 0 || inCart >= product.stock_available;
    addBtn.textContent = inCart > 0 ? `Add (+1, in cart: ${inCart})` : "Add to Cart";
    addBtn.addEventListener("click", () => {
      const current = state.cart.get(product.id) || 0;
      if (current < product.stock_available) {
        state.cart.set(product.id, current + 1);
        updateCartUi();
        renderCatalog();
      }
    });

    card.append(info, addBtn);
    els.catalogList.appendChild(card);
  }
}

function updateCartUi() {
  let totalQty = 0;
  for (const qty of state.cart.values()) {
    totalQty += qty;
  }
  els.cartItemsLabel.textContent = `${totalQty} item(s) across ${state.cart.size} SKU(s)`;
  els.checkoutSubmit.disabled = state.cart.size === 0;
}

async function submitCheckout() {
  if (state.cart.size === 0) {
    return;
  }

  hideFeedback();
  els.checkoutSubmit.disabled = true;

  const items = Array.from(state.cart.entries()).map(([product_id, quantity]) => ({
    product_id,
    quantity
  }));

  const idempotencyKey = (window.crypto && window.crypto.randomUUID)
    ? window.crypto.randomUUID()
    : `ui-${Date.now()}-${Math.random().toString(16).slice(2)}`;

  try {
    const created = await apiRequest("/api/v1/orders", {
      method: "POST",
      headers: {
        "Idempotency-Key": idempotencyKey
      },
      body: JSON.stringify({
        items,
        auto_fulfill: els.autoFulfillToggle.checked
      })
    });

    state.cart.clear();
    updateCartUi();

    const existingIdx = state.orders.findIndex((o) => o.id === created.id);
    if (existingIdx >= 0) {
      state.orders[existingIdx] = created;
    } else {
      state.orders.unshift(created);
    }

    renderOrders();
    await loadProducts();
  } catch (err) {
    showFeedback(err.message || "Could not place order.", true);
  } finally {
    updateCartUi();
  }
}

function renderOrders() {
  els.ordersList.replaceChildren();
  if (state.orders.length === 0) {
    const empty = document.createElement("p");
    empty.className = "product-meta";
    empty.textContent = "No orders placed yet.";
    els.ordersList.appendChild(empty);
    return;
  }

  const isPrivileged = state.user && (state.user.role === "Operator" || state.user.role === "Admin");

  for (const order of state.orders) {
    const row = document.createElement("div");
    row.className = "order-row";
    row.dataset.testid = `order-row-${order.id}`;

    const left = document.createElement("div");
    const idTitle = document.createElement("strong");
    idTitle.textContent = `#${order.id.slice(0, 8)} • ${Number(order.total_amount).toFixed(2)} ${order.currency}`;

    const sub = document.createElement("div");
    sub.className = "product-meta";
    sub.textContent = order.auto_fulfill ? "Auto-fulfill" : "Manual fulfillment";
    left.append(idTitle, sub);

    const actions = document.createElement("div");
    actions.className = "order-actions";

    const statusBadge = document.createElement("span");
    statusBadge.className = `badge badge-${order.status}`;
    statusBadge.dataset.testid = `order-status-${order.id}`;
    statusBadge.textContent = order.status;
    actions.appendChild(statusBadge);

    if (order.status === "Reserved" || order.status === "Packed") {
      if (isPrivileged) {
        const advBtn = document.createElement("button");
        advBtn.type = "button";
        advBtn.className = "btn btn-secondary";
        advBtn.dataset.testid = `advance-order-${order.id}`;
        advBtn.textContent = "Advance";
        advBtn.addEventListener("click", () => advanceOrder(order.id));
        actions.appendChild(advBtn);
      }

      const cancelBtn = document.createElement("button");
      cancelBtn.type = "button";
      cancelBtn.className = "btn btn-danger";
      cancelBtn.dataset.testid = `cancel-order-${order.id}`;
      cancelBtn.textContent = "Cancel";
      cancelBtn.addEventListener("click", () => cancelOrder(order.id));
      actions.appendChild(cancelBtn);
    }

    row.append(left, actions);
    els.ordersList.appendChild(row);
  }
}

async function cancelOrder(orderId) {
  hideFeedback();
  try {
    const updated = await apiRequest(`/api/v1/orders/${orderId}/cancel`, { method: "POST" });
    const idx = state.orders.findIndex((o) => o.id === orderId);
    if (idx >= 0) {
      state.orders[idx] = updated;
    }
    renderOrders();
    await loadProducts();
  } catch (err) {
    showFeedback(err.message || "Failed to cancel order.", true);
  }
}

async function advanceOrder(orderId) {
  hideFeedback();
  try {
    const updated = await apiRequest(`/api/v1/orders/${orderId}/advance`, { method: "POST" });
    const idx = state.orders.findIndex((o) => o.id === orderId);
    if (idx >= 0) {
      state.orders[idx] = updated;
    }
    renderOrders();
    await loadProducts();
  } catch (err) {
    showFeedback(err.message || "Failed to advance order.", true);
  }
}

function renderAdminStockList() {
  els.adminStockList.replaceChildren();
  const isPrivileged = state.user && (state.user.role === "Operator" || state.user.role === "Admin");
  if (!isPrivileged) {
    return;
  }

  for (const product of state.products) {
    const row = document.createElement("div");
    row.className = "admin-stock-row";

    const label = document.createElement("div");
    const strong = document.createElement("strong");
    strong.textContent = `${product.sku} — ${product.name}`;
    const details = document.createElement("div");
    details.className = "product-meta";
    details.textContent = `Total: ${product.stock_total} | Available: ${product.stock_available} | Reserved: ${product.stock_reserved}`;
    label.append(strong, details);

    const controls = document.createElement("div");
    controls.className = "stock-controls";

    const deltaInput = document.createElement("input");
    deltaInput.type = "number";
    deltaInput.step = "1";
    deltaInput.value = "5";
    deltaInput.dataset.testid = `stock-delta-${product.sku}`;

    const applyBtn = document.createElement("button");
    applyBtn.type = "button";
    applyBtn.className = "btn btn-primary";
    applyBtn.dataset.testid = `stock-apply-${product.sku}`;
    applyBtn.textContent = "Apply Delta";
    applyBtn.addEventListener("click", async () => {
      const delta = Number.parseInt(deltaInput.value, 10);
      if (Number.isNaN(delta)) {
        return;
      }
      hideFeedback();
      try {
        await apiRequest(`/api/v1/admin/products/${product.id}/stock`, {
          method: "PATCH",
          body: JSON.stringify({ delta, reason: "UI operator adjustment" })
        });
        await loadProducts();
      } catch (err) {
        showFeedback(err.message || "Failed to adjust stock.", true);
      }
    });

    controls.append(deltaInput, applyBtn);
    row.append(label, controls);
    els.adminStockList.appendChild(row);
  }
}

async function handleCreateProduct(event) {
  event.preventDefault();
  hideFeedback();

  const sku = document.getElementById("create-sku").value.trim();
  const name = document.getElementById("create-name").value.trim();
  const price = Number(document.getElementById("create-price").value);
  const currency = document.getElementById("create-currency").value;
  const initial_stock = Number.parseInt(document.getElementById("create-stock").value, 10);

  if (!sku || !name || !Number.isFinite(price) || price <= 0 || !Number.isInteger(initial_stock) || initial_stock < 0) {
    showFeedback("Please provide valid SKU, name, positive price, and non-negative initial stock.", true);
    return;
  }

  const submitBtn = event.target.querySelector('button[type="submit"]');
  if (submitBtn) {
    submitBtn.disabled = true;
  }

  try {
    await apiRequest("/api/v1/admin/products", {
      method: "POST",
      body: JSON.stringify({ sku, name, price, currency, initial_stock })
    });
    event.target.reset();
    document.getElementById("create-stock").value = "10";
    await loadProducts();
  } catch (err) {
    showFeedback(err.message || "Failed to create product.", true);
  } finally {
    if (submitBtn) {
      submitBtn.disabled = false;
    }
  }
}

els.tabLogin.addEventListener("click", () => setAuthMode("login"));
els.tabRegister.addEventListener("click", () => setAuthMode("register"));
els.authForm.addEventListener("submit", handleAuthSubmit);
els.logoutBtn.addEventListener("click", logout);
els.refreshCatalogBtn.addEventListener("click", () => loadProducts().catch(() => {}));
els.clearCartBtn.addEventListener("click", () => {
  state.cart.clear();
  updateCartUi();
  renderCatalog();
});
els.checkoutSubmit.addEventListener("click", submitCheckout);
els.createProductForm.addEventListener("submit", handleCreateProduct);
