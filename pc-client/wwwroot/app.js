(() => {
  const deviceSelect = document.getElementById("deviceSelect");
  const btnRefresh = document.getElementById("btnRefresh");
  const btnWifiUsb = document.getElementById("btnWifiUsb");
  const btnToggleIp = document.getElementById("btnToggleIp");
  const wifiPanel = document.getElementById("wifiPanel");
  const wifiEndpoint = document.getElementById("wifiEndpoint");
  const btnConnectIp = document.getElementById("btnConnectIp");
  const pairEndpoint = document.getElementById("pairEndpoint");
  const pairCode = document.getElementById("pairCode");
  const btnPairWifi = document.getElementById("btnPairWifi");

  const audioModeSelect = document.getElementById("audioModeSelect");
  const audioBadge = document.getElementById("audioBadge");
  const btnMute = document.getElementById("btnMute");
  const volumeSlider = document.getElementById("volumeSlider");
  const volumeValue = document.getElementById("volumeValue");
  const vuFill = document.getElementById("vuFill");

  const qualitySelect = document.getElementById("qualitySelect");
  const btnConnect = document.getElementById("btnConnect");
  const statusText = document.getElementById("statusText");
  const modelText = document.getElementById("modelText");
  const resText = document.getElementById("resText");
  const rateText = document.getElementById("rateText");

  const placeholder = document.getElementById("placeholder");
  const decoderCheck = document.getElementById("decoderCheck");
  const canvas = document.getElementById("screenCanvas");
  const ctx = canvas.getContext("2d");
  const toastBox = document.getElementById("toastBox");
  const btnScreenshot = document.getElementById("btnScreenshot");
  const btnFullscreen = document.getElementById("btnFullscreen");
  const stageWrap = document.querySelector(".stage-wrap");
  const quickBar = document.querySelector(".quick-bar");

  const PACKET_CONFIG = 0x02;
  const PACKET_KEYFRAME = 0x03;

  const QUALITY_PRESETS = {
    // maxSize limita o lado maior: 1280 = classe 720p, 1920 = classe 1080p, 0 = resolução nativa
    fast: { maxSize: 1280, bitrate: 4000000, maxFps: 60 },
    balanced: { maxSize: 1920, bitrate: 8000000, maxFps: 60 },
    max: { maxSize: 0, bitrate: 16000000, maxFps: 60 }
  };

  const KEY_MAP = {
    Enter: 66,
    Backspace: 67,
    Tab: 61,
    Escape: 4,
    ArrowUp: 19,
    ArrowDown: 20,
    ArrowLeft: 21,
    ArrowRight: 22,
    Delete: 112,
    Home: 122,
    End: 123,
    PageUp: 92,
    PageDown: 93,
    " ": 62
  };

  // Atalhos repassados ao Android como Ctrl+tecla (selecionar tudo, copiar, recortar, desfazer)
  const CTRL_KEY_MAP = { a: 29, c: 31, x: 52, z: 54 };
  const META_SHIFT = 0x41;
  const META_CTRL = 0x3000;

  let ws = null;
  let connected = false;
  let connecting = false;
  let settingsLoaded = false;
  let muted = false;
  let decoder = null;
  let decoderGeneration = 0;
  let configuring = false;
  let codecUnsupported = false;
  let pendingPackets = [];
  let waitingKeyframe = true;
  let frameTs = 0;
  let toastTimer = null;
  let activePointerId = null;

  if (typeof VideoDecoder !== "undefined" && window.isSecureContext) {
    decoderCheck.textContent = "";
  } else {
    decoderCheck.textContent = "Este navegador não consegue exibir o vídeo. Use Chrome ou Edge atualizado.";
  }

  function showToast(message, kind = "info") {
    toastBox.textContent = message;
    toastBox.className = "toast-box" + (kind !== "info" ? " " + kind : "");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toastBox.classList.add("hidden"), 4500);
  }

  function sendJson(obj) {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(obj));
    }
  }

  function connectWebSocket() {
    const proto = location.protocol === "https:" ? "wss:" : "ws:";
    ws = new WebSocket(`${proto}//${location.host}/ws`);
    ws.binaryType = "arraybuffer";

    ws.onopen = () => {
      statusText.textContent = connected ? "Espelhando" : "Pronto";
      sendJson({ cmd: "listDevices" });
    };

    ws.onclose = () => {
      lastDevicesJson = "";
      statusText.textContent = "Reconectando UI...";
      setTimeout(connectWebSocket, 1000);
    };

    ws.onmessage = (ev) => {
      if (typeof ev.data === "string") {
        handleJsonMessage(JSON.parse(ev.data));
      } else {
        handleBinaryPacket(new Uint8Array(ev.data));
      }
    };
  }

  function handleJsonMessage(msg) {
    switch (msg.type) {
      case "devices":
        renderDevices(msg.devices || []);
        break;

      case "state":
        setConnectedState(!!msg.connected);
        if (typeof msg.volume === "number") {
          volumeSlider.value = String(msg.volume);
          volumeValue.textContent = `${msg.volume}%`;
        }
        if (typeof msg.muted === "boolean") {
          setMuteUi(msg.muted);
        }
        if (msg.settings && !settingsLoaded) {
          settingsLoaded = true;
          selectIfExists(qualitySelect, msg.settings.quality);
          selectIfExists(audioModeSelect, msg.settings.audioMode);
          wifiEndpoint.value = msg.settings.wifiEndpoint || "";
        }
        if (msg.width && msg.height) {
          applyMeta(msg.width, msg.height, msg.audioActive, msg.model);
        }
        break;

      case "meta":
        applyMeta(msg.width, msg.height, msg.audioActive, msg.model);
        break;

      case "telemetry":
        vuFill.style.width = `${Math.round((msg.audioLevel || 0) * 100)}%`;
        rateText.textContent = `${msg.fps || 0} FPS · ${(msg.bitrateMbps || 0).toFixed(1)} Mbps`;
        break;

      case "toast":
        showToast(msg.message, "info");
        break;

      case "warn":
        showToast(msg.message, "warn");
        break;

      case "error":
        // Um erro de Wi-Fi/ADB durante o espelhamento não significa que a sessão caiu.
        showToast(msg.message, "error");
        if (connecting) {
          setConnectedState(false);
        }
        break;
    }
  }

  function selectIfExists(select, value) {
    if ([...select.options].some((o) => o.value === value)) {
      select.value = value;
    }
  }

  function describeDeviceState(state, transport) {
    switch (state) {
      case "device": return transport;
      case "unauthorized": return "Autorize na tela do celular";
      case "offline": return "Offline: reconecte o cabo";
      case "authorizing":
      case "connecting": return "Conectando...";
      default: return state;
    }
  }

  let lastDevicesJson = "";

  function renderDevices(devices) {
    // Recriar a lista sem necessidade fecharia o seletor enquanto o usuário escolhe.
    const json = JSON.stringify(devices);
    if (json === lastDevicesJson) {
      return;
    }
    lastDevicesJson = json;
    const prev = deviceSelect.value;
    deviceSelect.innerHTML = "";
    if (devices.length === 0) {
      const opt = document.createElement("option");
      opt.value = "";
      opt.textContent = "Nenhum aparelho detectado";
      deviceSelect.appendChild(opt);
      return;
    }
    for (const d of devices) {
      const serial = d.serial ?? d.Serial ?? "";
      const state = d.state ?? d.State ?? "";
      const model = d.model ?? d.Model ?? serial;
      const transport = d.transport ?? d.Transport ?? "ADB";

      const opt = document.createElement("option");
      opt.value = serial;
      opt.dataset.state = state;
      opt.textContent = `${model} (${describeDeviceState(state, transport)}) — ${serial}`;
      deviceSelect.appendChild(opt);
    }
    if (prev && [...deviceSelect.options].some((o) => o.value === prev)) {
      deviceSelect.value = prev;
    }
  }

  function setConnectedState(isConn) {
    connected = isConn;
    connecting = false;
    btnConnect.disabled = false;
    btnConnect.textContent = isConn ? "Encerrar Espelhamento" : "Iniciar Espelhamento";
    btnConnect.classList.toggle("connected", isConn);
    statusText.textContent = isConn ? "Espelhando" : "Pronto";
    if (!isConn) {
      placeholder.classList.remove("hidden");
      canvas.classList.add("hidden");
      audioBadge.textContent = "Desligado";
      audioBadge.classList.remove("active");
      vuFill.style.width = "0%";
      resText.textContent = "—";
      modelText.textContent = "—";
      rateText.textContent = "0 FPS · 0.0 Mbps";
      resetDecoder();
    }
  }

  function applyMeta(width, height, audioActive, model) {
    if (width > 0 && height > 0) {
      canvas.width = width;
      canvas.height = height;
      resText.textContent = `${width} × ${height}`;
      placeholder.classList.add("hidden");
      canvas.classList.remove("hidden");
      fitCanvas();
    }
    if (model) {
      modelText.textContent = model;
    }
    audioBadge.textContent = audioActive ? "Ativo (PC)" : "Sem áudio";
    audioBadge.classList.toggle("active", !!audioActive);
  }

  function resetDecoder() {
    decoderGeneration++;
    configuring = false;
    pendingPackets = [];
    waitingKeyframe = true;
    if (decoder) {
      try {
        decoder.close();
      } catch {}
      decoder = null;
    }
  }

  function extractAvcCodec(annexB) {
    for (let i = 0; i < annexB.length - 4; i++) {
      let nalStart = -1;
      if (annexB[i] === 0 && annexB[i + 1] === 0 && annexB[i + 2] === 1) {
        nalStart = i + 3;
      } else if (i + 4 < annexB.length && annexB[i] === 0 && annexB[i + 1] === 0 && annexB[i + 2] === 0 && annexB[i + 3] === 1) {
        nalStart = i + 4;
      }
      if (nalStart >= 0 && nalStart + 3 < annexB.length && (annexB[nalStart] & 0x1f) === 7) {
        const p = annexB[nalStart + 1].toString(16).padStart(2, "0");
        const c = annexB[nalStart + 2].toString(16).padStart(2, "0");
        const l = annexB[nalStart + 3].toString(16).padStart(2, "0");
        return `avc1.${p}${c}${l}`;
      }
    }
    return "avc1.42E02A";
  }

  // isConfigSupported() é assíncrono. Pacotes que chegam durante a configuração ficam em
  // pendingPackets e são processados depois, em ordem, para não perder o primeiro keyframe.
  async function configureDecoder(configPayload, firstPacket) {
    resetDecoder();
    if (typeof VideoDecoder === "undefined") {
      return;
    }
    const generation = decoderGeneration;
    configuring = true;
    if (firstPacket) {
      pendingPackets.push(firstPacket);
    }

    const codec = extractAvcCodec(configPayload);
    const candidates = [
      { codec, optimizeForLatency: true, hardwareAcceleration: "prefer-hardware" },
      { codec, optimizeForLatency: true, hardwareAcceleration: "no-preference" },
      { codec: "avc1.64002A", optimizeForLatency: true, hardwareAcceleration: "no-preference" }
    ];

    let chosen = null;
    for (const cfg of candidates) {
      try {
        const support = await VideoDecoder.isConfigSupported(cfg);
        if (support.supported) {
          chosen = cfg;
          break;
        }
      } catch {}
    }

    if (generation !== decoderGeneration) {
      return; // sessão encerrada ou reconfigurada enquanto esperávamos
    }
    configuring = false;

    if (!chosen) {
      codecUnsupported = true;
      pendingPackets = [];
      showToast("Este PC não consegue decodificar o vídeo H.264 do celular.", "error");
      return;
    }

    decoder = new VideoDecoder({
      output: (frame) => {
        try {
          if (canvas.width !== frame.displayWidth || canvas.height !== frame.displayHeight) {
            canvas.width = frame.displayWidth;
            canvas.height = frame.displayHeight;
            fitCanvas();
          }
          ctx.drawImage(frame, 0, 0, canvas.width, canvas.height);
        } finally {
          frame.close();
        }
      },
      error: (err) => {
        console.error("VideoDecoder error:", err);
        waitingKeyframe = true;
        sendJson({ cmd: "requestIdr" });
      }
    });
    decoder.configure(chosen);

    const queued = pendingPackets;
    pendingPackets = [];
    queued.forEach(handleBinaryPacket);
  }

  function handleBinaryPacket(packet) {
    if (packet.length < 2) {
      return;
    }
    const type = packet[0];
    const payload = packet.subarray(1);

    if (type === PACKET_CONFIG) {
      codecUnsupported = false;
      void configureDecoder(payload);
      return;
    }
    if (codecUnsupported) {
      return;
    }
    if (configuring) {
      pendingPackets.push(packet);
      return;
    }

    const isKey = type === PACKET_KEYFRAME;
    if (!decoder || decoder.state !== "configured") {
      if (isKey) {
        void configureDecoder(payload, packet); // o keyframe carrega SPS/PPS
      }
      return;
    }
    if (waitingKeyframe && !isKey) {
      return;
    }
    if (!isKey && decoder.decodeQueueSize > 8) {
      waitingKeyframe = true;
      sendJson({ cmd: "requestIdr" });
      return;
    }
    decodeChunk(isKey, payload);
  }

  function decodeChunk(isKey, payload) {
    try {
      frameTs += 16666;
      decoder.decode(new EncodedVideoChunk({
        type: isKey ? "key" : "delta",
        timestamp: frameTs,
        data: payload
      }));
      if (isKey) {
        waitingKeyframe = false;
      }
    } catch {
      waitingKeyframe = true;
      sendJson({ cmd: "requestIdr" });
    }
  }

  // Ajusta a imagem ao espaço livre mantendo a proporção (também amplia vídeos menores que a janela).
  function fitCanvas() {
    if (!canvas.width || !canvas.height || canvas.classList.contains("hidden")) {
      return;
    }
    const gap = 12;
    const availW = stageWrap.clientWidth - quickBar.offsetWidth - gap;
    const availH = stageWrap.clientHeight;
    const scale = Math.min(availW / canvas.width, availH / canvas.height);
    canvas.style.width = `${Math.max(1, Math.floor(canvas.width * scale))}px`;
    canvas.style.height = `${Math.max(1, Math.floor(canvas.height * scale))}px`;
  }

  function mapCanvasPoint(ev) {
    const rect = canvas.getBoundingClientRect();
    const viewW = Math.max(1, Math.round(rect.width));
    const viewH = Math.max(1, Math.round(rect.height));
    const x = Math.max(0, Math.min(viewW - 1, Math.round(ev.clientX - rect.left)));
    const y = Math.max(0, Math.min(viewH - 1, Math.round(ev.clientY - rect.top)));
    return { x, y, viewW, viewH };
  }

  function sendTouch(action, ev) {
    if (!ws || ws.readyState !== WebSocket.OPEN || !connected) {
      return;
    }
    const { x, y, viewW, viewH } = mapCanvasPoint(ev);
    const buf = new ArrayBuffer(14);
    const view = new DataView(buf);
    view.setUint8(0, 0x10);
    view.setUint8(1, action);
    view.setInt32(2, x, false);
    view.setInt32(6, y, false);
    view.setUint16(10, viewW, false);
    view.setUint16(12, viewH, false);
    ws.send(buf);
  }

  canvas.addEventListener("contextmenu", (e) => e.preventDefault());

  canvas.addEventListener("pointerdown", (ev) => {
    canvas.focus();
    if (!connected) return;
    if (ev.button === 2) {
      sendJson({ cmd: "key", action: 2, keyCode: 4 }); // Back
      return;
    }
    if (ev.button === 1) {
      sendJson({ cmd: "key", action: 2, keyCode: 3 }); // Home
      return;
    }
    if (ev.button !== 0) return;
    activePointerId = ev.pointerId;
    canvas.setPointerCapture(ev.pointerId);
    sendTouch(0, ev);
  });

  canvas.addEventListener("pointermove", (ev) => {
    if (activePointerId !== ev.pointerId || !connected) return;
    sendTouch(2, ev);
  });

  function releasePointer(ev) {
    if (activePointerId !== ev.pointerId) return;
    activePointerId = null;
    sendTouch(1, ev);
  }

  canvas.addEventListener("pointerup", releasePointer);
  canvas.addEventListener("pointercancel", releasePointer);

  canvas.addEventListener("wheel", (ev) => {
    if (!ws || ws.readyState !== WebSocket.OPEN || !connected) return;
    ev.preventDefault();
    const { x, y, viewW, viewH } = mapCanvasPoint(ev);
    const vScroll = ev.deltaY === 0 ? 0 : (ev.deltaY > 0 ? -1.5 : 1.5);
    const hScroll = ev.deltaX === 0 ? 0 : (ev.deltaX > 0 ? 1.5 : -1.5);
    const buf = new ArrayBuffer(21);
    const view = new DataView(buf);
    view.setUint8(0, 0x11);
    view.setInt32(1, x, false);
    view.setInt32(5, y, false);
    view.setUint16(9, viewW, false);
    view.setUint16(11, viewH, false);
    view.setFloat32(13, vScroll, false);
    view.setFloat32(17, hScroll, false);
    ws.send(buf);
  }, { passive: false });

  canvas.addEventListener("keydown", (ev) => {
    if (!connected) return;
    if ((ev.ctrlKey || ev.metaKey) && ev.key.toLowerCase() === "v") {
      return; // handled by paste event
    }
    // AltGr chega como Ctrl+Alt no Windows, mas serve para digitar (ex.: "/" e "?" no ABNT2)
    const altGr = ev.getModifierState("AltGraph") || (ev.ctrlKey && ev.altKey);
    const ctrl = ev.ctrlKey && !altGr;
    const androidKey = KEY_MAP[ev.key] || (ctrl && !ev.altKey ? CTRL_KEY_MAP[ev.key.toLowerCase()] : 0);
    if (androidKey) {
      ev.preventDefault();
      const metaState = (ev.shiftKey ? META_SHIFT : 0) | (ctrl ? META_CTRL : 0);
      sendJson({ cmd: "key", action: 2, keyCode: androidKey, metaState });
      return;
    }
    if (ev.key.length === 1 && (altGr || (!ev.ctrlKey && !ev.altKey && !ev.metaKey))) {
      ev.preventDefault();
      sendJson({ cmd: "text", text: ev.key });
    }
  });

  window.addEventListener("paste", (ev) => {
    if (!connected) return;
    const activeTag = document.activeElement?.tagName;
    if (activeTag === "INPUT") return;
    const text = ev.clipboardData?.getData("text/plain");
    if (text) {
      ev.preventDefault();
      sendJson({ cmd: "text", text });
    }
  });

  function setMuteUi(isMuted) {
    muted = isMuted;
    btnMute.textContent = muted ? "Mudo" : "Som Ativo";
  }

  function saveSettings() {
    sendJson({ cmd: "saveSettings", quality: qualitySelect.value, audioMode: audioModeSelect.value });
  }

  qualitySelect.addEventListener("change", saveSettings);
  audioModeSelect.addEventListener("change", saveSettings);

  btnRefresh.addEventListener("click", () => sendJson({ cmd: "listDevices" }));
  btnToggleIp.addEventListener("click", () => wifiPanel.classList.toggle("hidden"));

  btnWifiUsb.addEventListener("click", () => {
    const serial = deviceSelect.value;
    if (!serial) {
      showToast("Selecione um aparelho conectado por USB.", "warn");
      return;
    }
    showToast("Ativando Wi-Fi no celular...");
    sendJson({ cmd: "enableWifi", serial });
  });

  btnConnectIp.addEventListener("click", () => {
    const endpoint = wifiEndpoint.value.trim();
    if (!endpoint) return;
    showToast(`Conectando em ${endpoint}...`);
    sendJson({ cmd: "connectWifi", endpoint });
  });

  btnPairWifi.addEventListener("click", () => {
    const endpoint = pairEndpoint.value.trim();
    const code = pairCode.value.trim();
    if (!endpoint || !code) return;
    sendJson({ cmd: "pairWifi", endpoint, code });
  });

  btnMute.addEventListener("click", () => {
    setMuteUi(!muted);
    sendJson({ cmd: "setMute", muted });
  });

  volumeSlider.addEventListener("input", () => {
    const vol = Number(volumeSlider.value);
    volumeValue.textContent = `${vol}%`;
    sendJson({ cmd: "setVolume", volume: vol });
  });

  btnConnect.addEventListener("click", () => {
    if (connected) {
      sendJson({ cmd: "disconnect" });
      return;
    }
    const serial = deviceSelect.value;
    if (!serial) {
      showToast("Nenhum aparelho detectado. Confira o cabo e a Depuração USB.", "warn");
      return;
    }
    const deviceState = deviceSelect.selectedOptions?.[0]?.dataset?.state;
    if (deviceState === "unauthorized") {
      showToast("Aceite o aviso 'Permitir depuração USB' na tela do celular.", "warn");
      return;
    }
    if (deviceState !== "device") {
      showToast("O aparelho não está pronto. Desconecte e reconecte o cabo.", "warn");
      return;
    }
    const q = QUALITY_PRESETS[qualitySelect.value] || QUALITY_PRESETS.balanced;
    connecting = true;
    btnConnect.disabled = true;
    btnConnect.textContent = "Conectando...";
    statusText.textContent = "Conectando...";
    saveSettings();
    sendJson({
      cmd: "connect",
      serial,
      maxSize: q.maxSize,
      bitrate: q.bitrate,
      maxFps: q.maxFps,
      audioMode: audioModeSelect.value
    });
  });

  document.querySelectorAll(".qbtn[data-key]").forEach((btn) => {
    btn.addEventListener("click", () => {
      if (!connected) return;
      const keyCode = Number(btn.getAttribute("data-key"));
      sendJson({ cmd: "key", action: 2, keyCode });
      canvas.focus(); // o teclado continua indo para o celular depois do clique
    });
  });

  new ResizeObserver(fitCanvas).observe(stageWrap);

  btnScreenshot.addEventListener("click", () => {
    if (!connected || canvas.width === 0) return;
    const link = document.createElement("a");
    link.download = `android-${Date.now()}.png`;
    link.href = canvas.toDataURL("image/png");
    link.click();
  });

  btnFullscreen.addEventListener("click", () => {
    if (!document.fullscreenElement) {
      document.querySelector(".stage-area").requestFullscreen().catch(() => {});
    } else {
      document.exitFullscreen().catch(() => {});
    }
  });

  connectWebSocket();
  setInterval(() => {
    if (!connected && !connecting) {
      sendJson({ cmd: "listDevices" });
    }
  }, 2500);
})();
