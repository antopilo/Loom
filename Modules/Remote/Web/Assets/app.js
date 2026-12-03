// Loom's web client: pairs with a Loom host, connects over the secure channel of docs/remote.md and shows its chats.
// Plain ES2022 with no build step and nothing loaded from elsewhere; the host serves this file as is.

const PROTOCOL_VERSION = 2;
const HANDSHAKE_MS = 15000;
const MAX_RETRY_MS = 15000;
const CACHED_CHATS = 8;

const utf8 = new TextEncoder();
const fromUtf8 = new TextDecoder();

// ---------- Bytes and ids ----------

function encodeBase64Url(bytes) {
	let binary = '';
	for (const value of new Uint8Array(bytes)) {
		binary += String.fromCharCode(value);
	}
	return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function decodeBase64Url(text) {
	const base64 = String(text).replace(/-/g, '+').replace(/_/g, '/');
	const binary = atob(base64 + '==='.slice((base64.length + 3) % 4));
	const bytes = new Uint8Array(binary.length);
	for (let index = 0; index < binary.length; index++) {
		bytes[index] = binary.charCodeAt(index);
	}
	return bytes;
}

function concatBytes(...parts) {
	const joined = new Uint8Array(parts.reduce((sum, part) => sum + part.length, 0));
	let offset = 0;
	for (const part of parts) {
		joined.set(part, offset);
		offset += part.length;
	}
	return joined;
}

function sameBytes(buffer, bytes) {
	if (!buffer) {
		return false;
	}
	const other = new Uint8Array(buffer);
	return other.length === bytes.length && other.every((value, index) => value === bytes[index]);
}

async function sha256(bytes) {
	return new Uint8Array(await crypto.subtle.digest('SHA-256', bytes));
}

async function computeHostId(spki) {
	return encodeBase64Url(await sha256(spki)).slice(0, 22);
}

function newGuid() {
	return crypto.randomUUID().replaceAll('-', '');
}

// Frames name chats by GUIDs in N form; store objects carry them in D form.
function toGuidN(id) {
	return id ? String(id).replaceAll('-', '').toLowerCase() : null;
}

function toGuidD(id) {
	return `${id.slice(0, 8)}-${id.slice(8, 12)}-${id.slice(12, 16)}-${id.slice(16, 20)}-${id.slice(20)}`;
}

class RemoteError extends Error {
	constructor(code, message) {
		super(message);
		this.code = code;
	}
}

// ---------- Saved keys (IndexedDB keeps the non-extractable private key) ----------

let databasePromise = null;

function openDatabase() {
	databasePromise ??= new Promise((resolve, reject) => {
		const request = indexedDB.open('loom', 1);
		request.onupgradeneeded = () => request.result.createObjectStore('keys');
		request.onsuccess = () => resolve(request.result);
		request.onerror = () => reject(request.error);
	});
	return databasePromise;
}

async function runStore(mode, action) {
	const database = await openDatabase();
	return new Promise((resolve, reject) => {
		const transaction = database.transaction('keys', mode);
		const request = action(transaction.objectStore('keys'));
		transaction.oncomplete = () => resolve(request.result ?? null);
		transaction.onerror = () => reject(transaction.error);
	});
}

const readSaved = key => runStore('readonly', store => store.get(key));
const writeSaved = (key, value) => runStore('readwrite', store => store.put(value, key));
const deleteSaved = key => runStore('readwrite', store => store.delete(key));

// Paired hosts are kept as host:<hostId>, so several hosts behind one relay origin keep their own record.
const hostKey = hostId => 'host:' + hostId;

// Names the host a relay page at <prefix>/h/<hostId>/ belongs to, or null on a host's own origin.
function pageHostId() {
	return /\/h\/([A-Za-z0-9_-]+)\//.exec(location.pathname)?.[1] ?? null;
}

// Reads the paired host this page talks to: the relay page's own host, or else the most recently paired one.
async function readHost() {
	const relayed = pageHostId();
	if (relayed) {
		return readSaved(hostKey(relayed));
	}
	const hosts = await runStore('readonly', store => store.getAll(IDBKeyRange.bound('host:', 'host:\uffff')));
	return hosts.reduce((latest, host) => !latest || (host.paired ?? 0) > (latest.paired ?? 0) ? host : latest, null);
}

const writeHost = host => writeSaved(hostKey(host.hostId), { ...host, paired: Date.now() });

// The device's static key pair; the private key can be used but never read back.
async function ensureDevice() {
	const saved = await readSaved('device');
	if (saved) {
		return saved;
	}
	const pair = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
	const spki = new Uint8Array(await crypto.subtle.exportKey('spki', pair.publicKey));
	const device = { id: newGuid(), key: pair.privateKey, publicKey: encodeBase64Url(spki) };
	await writeSaved('device', device);
	return device;
}

// ---------- Socket ----------

// The host serves the page at its root and listens on /loom; a relay serves it at <prefix>/h/<hostId>/ and carries the socket on <prefix>/device/<hostId>.
function socketUrl() {
	const origin = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host;
	const relayed = /^(.*)\/h\/([A-Za-z0-9_-]+)\//.exec(location.pathname);
	return origin + (relayed ? relayed[1] + '/device/' + relayed[2] : '/loom');
}

// Wraps a WebSocket: messages queue until read with receive(), or go to a listener once one is set.
class Socket {
	#socket;
	#queue = [];
	#waiters = [];
	#onMessage = null;
	#onClose = null;
	#closed = false;

	static open(url) {
		return new Promise((resolve, reject) => {
			const socket = new WebSocket(url);
			socket.binaryType = 'arraybuffer';
			const wrapper = new Socket(socket);
			socket.onopen = () => resolve(wrapper);
			socket.onerror = () => reject(new RemoteError('offline', 'Loom cannot reach the host.'));
		});
	}

	constructor(socket) {
		this.#socket = socket;
		socket.onmessage = event => this.#deliver(event.data);
		socket.onclose = () => this.#close();
	}

	receive(timeout) {
		if (this.#queue.length > 0) {
			return Promise.resolve(this.#queue.shift());
		}
		if (this.#closed) {
			return Promise.resolve(null);
		}
		return new Promise((resolve, reject) => {
			const waiter = { resolve, timer: 0 };
			waiter.timer = setTimeout(() => {
				this.#waiters.splice(this.#waiters.indexOf(waiter), 1);
				reject(new RemoteError('timeout', 'The host did not answer in time.'));
			}, timeout);
			this.#waiters.push(waiter);
		});
	}

	listen(onMessage, onClose) {
		this.#onMessage = onMessage;
		this.#onClose = onClose;
		for (const data of this.#queue.splice(0)) {
			onMessage(data);
		}
		if (this.#closed) {
			onClose();
		}
	}

	sendText(frame) {
		this.#socket.send(JSON.stringify(frame));
	}

	sendBinary(bytes) {
		this.#socket.send(bytes);
	}

	close() {
		this.#socket.close();
	}

	#deliver(data) {
		if (this.#onMessage) {
			this.#onMessage(data);
		} else if (this.#waiters.length > 0) {
			const waiter = this.#waiters.shift();
			clearTimeout(waiter.timer);
			waiter.resolve(data);
		} else {
			this.#queue.push(data);
		}
	}

	#close() {
		if (this.#closed) {
			return;
		}
		this.#closed = true;
		for (const waiter of this.#waiters.splice(0)) {
			clearTimeout(waiter.timer);
			waiter.resolve(null);
		}
		this.#onClose?.();
	}
}

function readText(data) {
	if (data === null) {
		throw new RemoteError('closed', 'The host closed the connection.');
	}
	if (typeof data !== 'string') {
		throw new RemoteError('bad-request', 'The host sent an unexpected message.');
	}
	const frame = JSON.parse(data);
	if (frame.t === 'err') {
		throw new RemoteError(frame.code ?? 'failed', frame.message ?? 'The host refused the connection.');
	}
	return frame;
}

// ---------- Secure channel ----------

function buildNonce(counter) {
	const nonce = new Uint8Array(12);
	new DataView(nonce.buffer).setBigUint64(4, counter, true);
	return nonce;
}

// Each message: counter (8 bytes, little-endian) ‖ AES-256-GCM ciphertext ‖ tag; counters start at 0 and rise by one per direction.
class SecureChannel {
	#socket;
	#sendKey;
	#receiveKey;
	#sendCounter = 0n;
	#receiveCounter = 0n;
	#sending = Promise.resolve();
	#receiving = Promise.resolve();
	#failed = false;

	constructor(socket, sendKey, receiveKey) {
		this.#socket = socket;
		this.#sendKey = sendKey;
		this.#receiveKey = receiveKey;
	}

	send(frame) {
		const counter = this.#sendCounter++;
		const plaintext = utf8.encode(JSON.stringify(frame));
		// Encryption is asynchronous, so a chain keeps the messages in counter order.
		const task = this.#sending.then(async () => {
			const sealed = new Uint8Array(await crypto.subtle.encrypt({ name: 'AES-GCM', iv: buildNonce(counter), tagLength: 128 }, this.#sendKey, plaintext));
			const message = new Uint8Array(8 + sealed.length);
			new DataView(message.buffer).setBigUint64(0, counter, true);
			message.set(sealed, 8);
			this.#socket.sendBinary(message);
		});
		this.#sending = task.catch(() => {});
		return task;
	}

	async open(data) {
		if (!(data instanceof ArrayBuffer) || data.byteLength < 24) {
			throw new RemoteError('failed', 'A message is not an encrypted frame.');
		}
		const counter = new DataView(data).getBigUint64(0, true);
		if (counter !== this.#receiveCounter) {
			throw new RemoteError('failed', `A message carries counter ${counter} where ${this.#receiveCounter} was due.`);
		}
		let plaintext;
		try {
			plaintext = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: buildNonce(counter), tagLength: 128 }, this.#receiveKey, new Uint8Array(data, 8));
		} catch {
			throw new RemoteError('failed', 'A message failed to decrypt.');
		}
		this.#receiveCounter++;
		return JSON.parse(fromUtf8.decode(plaintext));
	}

	listen(onFrame, onClose) {
		this.#socket.listen(data => {
			this.#receiving = this.#receiving.then(async () => {
				if (this.#failed) {
					return;
				}
				try {
					onFrame(await this.open(data));
				} catch (error) {
					// A broken message ends the connection, as on the host.
					this.#failed = true;
					console.error(error);
					this.#socket.close();
				}
			});
		}, onClose);
	}

	close() {
		this.#socket.close();
	}
}

const importPublicKey = bytes => crypto.subtle.importKey('spki', bytes, { name: 'ECDH', namedCurve: 'P-256' }, false, []);

async function deriveSecret(publicKey, privateKey) {
	return new Uint8Array(await crypto.subtle.deriveBits({ name: 'ECDH', public: publicKey }, privateKey, 256));
}

// The connect handshake: hello both ways, 3DH, HKDF-SHA256 into one key per direction, then the encrypted ready frames. The salt binds both hello
// frames as sent, so nobody between the two can change them. A host record from a pairing names the device id it paired under.
async function runHandshake(socket, device, host) {
	const ephemeral = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
	const ephemeralKey = new Uint8Array(await crypto.subtle.exportKey('spki', ephemeral.publicKey));
	const hello = { t: 'hello', v: PROTOCOL_VERSION, deviceId: host.deviceId ?? device.id, eph: encodeBase64Url(ephemeralKey) };
	const helloBytes = utf8.encode(JSON.stringify(hello));
	socket.sendText(hello);

	const answerData = await socket.receive(HANDSHAKE_MS);
	const answer = readText(answerData);
	const answerBytes = utf8.encode(answerData);
	if (answer.t !== 'hello') {
		throw new RemoteError('bad-request', `The host answered ${answer.t} where hello was due.`);
	}
	if (answer.v !== PROTOCOL_VERSION) {
		throw new RemoteError('version', 'The host speaks another protocol version. Reload this page.');
	}
	const hostKey = decodeBase64Url(host.hostKey);
	if (answer.hostId !== host.hostId || await computeHostId(hostKey) !== host.hostId) {
		throw new RemoteError('failed', 'The host is not the paired host.');
	}
	const hostEphemeralKey = decodeBase64Url(answer.eph);
	const hostStatic = await importPublicKey(hostKey);
	const hostEphemeral = await importPublicKey(hostEphemeralKey);
	const ikm = concatBytes(
		await deriveSecret(hostEphemeral, ephemeral.privateKey),
		await deriveSecret(hostEphemeral, device.key),
		await deriveSecret(hostStatic, ephemeral.privateKey));
	const salt = await sha256(concatBytes(ephemeralKey, hostEphemeralKey, await sha256(helloBytes), await sha256(answerBytes)));
	const material = await crypto.subtle.importKey('raw', ikm, 'HKDF', false, ['deriveKey']);
	const deriveKey = (info, usage) => crypto.subtle.deriveKey(
		{ name: 'HKDF', hash: 'SHA-256', salt, info: utf8.encode(info) }, material, { name: 'AES-GCM', length: 256 }, false, [usage]);
	const channel = new SecureChannel(socket, await deriveKey('loom c2h v1', 'encrypt'), await deriveKey('loom h2c v1', 'decrypt'));

	await channel.send({ t: 'ready' });
	const reply = await socket.receive(HANDSHAKE_MS);
	if (reply === null) {
		throw new RemoteError('closed', 'The host closed the connection during the handshake.');
	}
	if ((await channel.open(reply)).t !== 'ready') {
		throw new RemoteError('bad-request', 'The host did not confirm the connection.');
	}
	return { channel, scopes: Array.isArray(answer.scopes) ? answer.scopes : [] };
}

// ---------- Pairing ----------

async function readPairingLink(payload) {
	try {
		const data = JSON.parse(fromUtf8.decode(decodeBase64Url(payload)));
		if (typeof data.hostId !== 'string' || typeof data.hostKey !== 'string' || typeof data.secret !== 'string') {
			return null;
		}
		if (decodeBase64Url(data.secret).length !== 32 || await computeHostId(decodeBase64Url(data.hostKey)) !== data.hostId) {
			return null;
		}
		return data;
	} catch {
		return null;
	}
}

// Each pairing uses a new device id, kept in the host's record: a host refuses to pair an id it already knows.
async function pairDevice(link, name) {
	const device = await ensureDevice();
	const deviceId = newGuid();
	const socket = await Socket.open(socketUrl());
	try {
		const secret = await crypto.subtle.importKey('raw', decodeBase64Url(link.secret), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
		const mac = await crypto.subtle.sign('HMAC', secret, utf8.encode(link.hostId + '.' + device.publicKey));
		socket.sendText({ t: 'pair', deviceId, name, deviceKey: device.publicKey, mac: encodeBase64Url(mac) });
		const answer = readText(await socket.receive(HANDSHAKE_MS));
		if (answer.t !== 'paired' || answer.hostId !== link.hostId) {
			throw new RemoteError('failed', 'The host is not the one the pairing link names.');
		}
		await writeHost({ hostId: link.hostId, hostKey: link.hostKey, deviceId });
	} finally {
		socket.close();
	}
}

function guessDeviceName() {
	const agent = navigator.userAgent;
	if (/iPhone/.test(agent)) {
		return 'iPhone';
	}
	if (/iPad/.test(agent) || (/Macintosh/.test(agent) && navigator.maxTouchPoints > 1)) {
		return 'iPad';
	}
	if (/Android/.test(agent)) {
		return /Mobile/.test(agent) ? 'Android phone' : 'Android tablet';
	}
	if (/Macintosh/.test(agent)) {
		return 'Mac browser';
	}
	if (/Windows/.test(agent)) {
		return 'Windows browser';
	}
	return 'Browser';
}

// ---------- Requests and pushes ----------

class Rpc {
	#channel;
	#nextId = 0;
	#pending = new Map();
	#pushes = new Map();
	closed = false;

	constructor(channel) {
		this.#channel = channel;
	}

	on(type, handler) {
		this.#pushes.set(type, handler);
	}

	request(type, fields = {}) {
		if (this.closed) {
			return Promise.reject(new RemoteError('closed', 'Not connected to the host.'));
		}
		const id = ++this.#nextId;
		return new Promise((resolve, reject) => {
			this.#pending.set(id, { resolve, reject });
			this.#channel.send({ ...fields, t: type, id }).catch(error => {
				this.#pending.delete(id);
				reject(error);
			});
		});
	}

	dispatch(frame) {
		if ((frame.t === 'ok' || frame.t === 'err') && typeof frame.re === 'number') {
			const pending = this.#pending.get(frame.re);
			if (pending) {
				this.#pending.delete(frame.re);
				if (frame.t === 'ok') {
					pending.resolve(frame);
				} else {
					pending.reject(new RemoteError(frame.code ?? 'failed', frame.message ?? 'The request failed.'));
				}
			}
			return;
		}
		if (typeof frame.id === 'number') {
			this.#channel.send({ t: 'err', re: frame.id, code: 'bad-request', message: `The web client does not answer ${frame.t}.` });
			return;
		}
		this.#pushes.get(frame.t)?.(frame);
	}

	close() {
		this.closed = true;
		this.#channel.close();
		for (const pending of this.#pending.values()) {
			pending.reject(new RemoteError('closed', 'The connection closed.'));
		}
		this.#pending.clear();
	}
}

// ---------- State ----------

const state = {
	ready: false,
	paired: false,
	revoked: false,
	pairing: null,
	pairError: '',
	rpc: null,
	connected: false,
	everConnected: false,
	// Raised whenever the page drops its host, such as after pairing with another, so a connection to the earlier one under way is abandoned.
	epoch: 0,
	hostId: null,
	scopes: [],
	hostName: '',
	boot: null,
	projects: [],
	conversations: new Map(),
	working: new Set(),
	// The chats whose agent waits for the user's answer.
	waiting: new Set(),
	browserTabs: new Map(),
	profile: null,
	chat: null,
	chats: new Map(),
	steer: false,
	pushOn: false,
	search: '',
	// Whether this page opened the chat it shows, so closing it goes back through the history rather than adding to it.
	openedHere: false,
	retryDelay: 1000,
	retryTimer: 0,
	connecting: false,
	syncTimer: 0,
};

// A relay origin serves the pages of several hosts, so what the page remembers outside IndexedDB is kept per host.
const profileKey = hostId => 'loom.profile.' + hostId;

// Takes the host this page talks to, with the account profile the user last chose for it.
function useHost(hostId) {
	if (state.hostId !== hostId) {
		state.hostId = hostId;
		state.profile = hostId ? localStorage.getItem(profileKey(hostId)) : null;
	}
}

const canControl = () => state.scopes.includes('control');

// The account profiles the host's chats and projects use; the list shows one at a time.
function listProfiles() {
	return ['Work', 'Personal'].filter(profile => [...state.conversations.values()].some(info => info.hasChat !== false && info.profile === profile)
		|| state.projects.some(project => project.profile === profile));
}

function currentProfile() {
	const profiles = listProfiles();
	return profiles.includes(state.profile) ? state.profile : (profiles[0] ?? 'Work');
}

function scheduleRetry() {
	clearTimeout(state.retryTimer);
	if (document.hidden || !state.paired) {
		return;
	}
	state.retryTimer = setTimeout(connect, state.retryDelay);
	state.retryDelay = Math.min(state.retryDelay * 2, MAX_RETRY_MS);
}

async function connect() {
	if (state.connecting || state.rpc) {
		return;
	}
	state.connecting = true;
	clearTimeout(state.retryTimer);
	const epoch = state.epoch;
	let socket = null;
	let host = null;
	try {
		const device = await ensureDevice();
		host = await readHost();
		if (epoch !== state.epoch) {
			return;
		}
		state.paired = Boolean(host);
		if (!host) {
			render();
			return;
		}
		useHost(host.hostId);
		showBanner(state.everConnected ? 'Reconnecting…' : 'Connecting…');
		socket = await Socket.open(socketUrl());
		const { channel, scopes } = await runHandshake(socket, device, host);
		if (epoch !== state.epoch) {
			// The page paired with another host meanwhile.
			socket.close();
			return;
		}
		const rpc = new Rpc(channel);
		registerPushes(rpc);
		state.rpc = rpc;
		state.scopes = scopes;
		channel.listen(frame => rpc.dispatch(frame), () => handleDisconnect(rpc));
		await syncWith(rpc);
		if (state.rpc !== rpc) {
			return;
		}
		state.connected = true;
		state.everConnected = true;
		state.retryDelay = 1000;
		showBanner(null);
		render();
		// A hidden page stays detached, so the host sends this device web pushes; showing it attaches the chat.
		if (state.chat && !document.hidden) {
			attachChat(state.chat);
		}
		refreshPush();
	} catch (error) {
		socket?.close();
		if (epoch !== state.epoch) {
			return;
		}
		if (error.code === 'revoked') {
			// The answer is not authenticated, so the pairing stays; the page only says what the host answered.
			state.paired = false;
			state.revoked = true;
			showBanner(null);
			render();
			return;
		}
		showBanner(error.message, true);
		scheduleRetry();
	} finally {
		state.connecting = false;
		if (epoch !== state.epoch) {
			// The page dropped this host while connecting to it; it connects to the one it now has.
			connect();
		}
	}
}

// Drops the connection and everything the page holds of its host, such as before talking to a host it just paired with.
function dropHost() {
	state.epoch++;
	clearTimeout(state.retryTimer);
	clearTimeout(state.syncTimer);
	const rpc = state.rpc;
	state.rpc = null;
	rpc?.close();
	state.connected = false;
	state.scopes = [];
	state.hostName = '';
	state.boot = null;
	state.projects = [];
	state.conversations = new Map();
	state.working = new Set();
	state.waiting = new Set();
	state.browserTabs = new Map();
	state.chat = null;
	state.chats.clear();
	state.pushOn = false;
	state.retryDelay = 1000;
	state.everConnected = false;
	useHost(null);
}

function handleDisconnect(rpc) {
	if (state.rpc !== rpc) {
		return;
	}
	rpc.close();
	state.rpc = null;
	state.connected = false;
	if (state.chat) {
		state.chat.attached = false;
		state.chat.buffer = null;
	}
	showBanner('Reconnecting…');
	renderHeader();
	renderSession();
	scheduleRetry();
}

function registerPushes(rpc) {
	rpc.on('store', frame => receiveListPush(rpc, frame));
	rpc.on('working', frame => receiveListPush(rpc, frame));
	// The whole set each time, so it applies in any order with the sync answer.
	rpc.on('waiting', frame => {
		state.waiting = new Set((Array.isArray(frame.chats) ? frame.chats : []).map(toGuidN));
		renderListSoon();
	});
	for (const type of ['browser.tab', 'browser.closed']) {
		rpc.on(type, frame => {
			// Tab pushes may come before the browser snapshot; they wait for it, and only tabs newer than its own apply.
			if (rpc.browserHeld) {
				rpc.browserHeld.push(frame);
			} else {
				applyBrowserPush(frame);
			}
		});
	}
	for (const type of ['state', 'msg', 'msgs', 'tool', 'evt']) {
		rpc.on(type, frame => {
			const chat = state.chat;
			if (!chat || chat.id !== toGuidN(frame.ch)) {
				return;
			}
			// Pushes may come before the attach answer; they wait for it and only newer ones apply.
			if (chat.buffer) {
				chat.buffer.push(frame);
			} else if (chat.attached) {
				applyChatPush(chat, frame);
			}
		});
	}
}

// Store and working pushes wait while a sync is under way, so its snapshot cannot overwrite them; afterwards only those newer than the
// snapshot's revision apply.
function receiveListPush(rpc, frame) {
	if (rpc.held) {
		rpc.held.push(frame);
		return;
	}
	applyListPush(frame);
}

function applyListPush(frame) {
	if (frame.t !== 'working') {
		applyStoreOp(frame.op);
		return;
	}
	const id = toGuidN(frame.ch);
	if (frame.busy) {
		state.working.add(id);
	} else {
		state.working.delete(id);
	}
	renderListSoon();
}

// One sync at a time per connection: overlapping ones would share the held pushes, and an earlier answer could apply pushes that a later
// snapshot then overwrites.
function syncWith(rpc) {
	const run = (rpc.syncing ?? Promise.resolve()).catch(() => {}).then(() => runSync(rpc));
	rpc.syncing = run;
	return run;
}

async function runSync(rpc) {
	rpc.held = [];
	rpc.browserHeld = [];
	try {
		const snapshot = await rpc.request('sync');
		if (state.rpc !== rpc) {
			return;
		}
		applySync(snapshot);
		const revision = snapshot.rev ?? -1;
		const held = rpc.held;
		rpc.held = null;
		for (const frame of held) {
			if ((frame.rev ?? Infinity) > revision) {
				applyListPush(frame);
			}
		}
		await syncBrowser(rpc);
	} finally {
		rpc.held = null;
		rpc.browserHeld = null;
	}
}

// The session's browser tabs, which this page lists but cannot show: pages open in Loom on a computer.
async function syncBrowser(rpc) {
	let snapshot;
	try {
		snapshot = await rpc.request('browser.sync');
	} catch (error) {
		if (error instanceof RemoteError) {
			// A host without browser tabs.
			return;
		}
		throw error;
	}
	state.browserTabs = new Map((snapshot.tabs ?? []).map(tab => [toGuidN(tab.id), tab]));
	const held = rpc.browserHeld ?? [];
	rpc.browserHeld = null;
	for (const frame of held) {
		applyBrowserPush(frame);
	}
}

function applyBrowserPush(frame) {
	if (frame.t === 'browser.closed') {
		state.browserTabs.delete(toGuidN(frame.tab));
	} else if (frame.tab && typeof frame.tab === 'object') {
		const id = toGuidN(frame.tab.id);
		const known = state.browserTabs.get(id);
		if (!known || (frame.tab.rev ?? 0) > (known.rev ?? 0)) {
			state.browserTabs.set(id, frame.tab);
		}
	}
	renderListSoon();
}

function applySync(snapshot) {
	state.projects = Array.isArray(snapshot.projects) ? snapshot.projects : [];
	state.conversations = new Map((snapshot.conversations ?? []).map(info => [toGuidN(info.id), info]));
	state.working = new Set((snapshot.working ?? []).map(toGuidN));
	state.waiting = new Set((snapshot.waiting ?? []).map(toGuidN));
	state.hostName = snapshot.hostName ?? '';
	if (snapshot.theme) {
		applyTheme(snapshot.theme);
		keepTheme(snapshot.theme).catch(() => {});
	}
	if (state.boot !== null && snapshot.boot !== state.boot) {
		// Another host process: sequence numbers start over, so cached chats load again in full.
		state.chats.clear();
		if (state.chat) {
			state.chat.seq = -1;
		}
	}
	state.boot = snapshot.boot ?? null;
}

function requestSync() {
	clearTimeout(state.syncTimer);
	state.syncTimer = setTimeout(async () => {
		const rpc = state.rpc;
		if (!rpc) {
			return;
		}
		try {
			await syncWith(rpc);
			renderList();
			renderHeader();
		} catch {
			// A closed connection syncs again when it reconnects.
		}
	}, 300);
}

function applyStoreOp(op) {
	const args = op?.a ?? {};
	if (op?.s === 'projects') {
		const id = toGuidN(args.id);
		const index = state.projects.findIndex(project => toGuidN(project.id) === id);
		if (op.op === 'Create' && index < 0) {
			state.projects.push({ id: args.id, profile: args.profile, name: args.name, directory: args.directory });
		} else if (op.op === 'Update' && index >= 0) {
			state.projects[index] = { ...state.projects[index], name: args.name, directory: args.directory };
		} else if (op.op === 'Delete') {
			if (index >= 0) {
				state.projects.splice(index, 1);
			}
		} else {
			requestSync();
		}
	} else if (op?.s === 'conversations') {
		const id = toGuidN(args.id);
		const info = state.conversations.get(id);
		const update = changes => {
			if (info) {
				state.conversations.set(id, { ...info, ...changes });
			}
		};
		switch (op.op) {
			case 'CreateConversation':
				if (!info) {
					state.conversations.set(id, {
						id: args.id, profile: args.profile, projectId: args.projectId ?? null, title: (args.title ?? '').trim() || 'New chat',
						updatedAt: args.createdAt, createdAt: args.createdAt, hasChat: args.hasChat ?? true, isPinned: false, position: null,
					});
				}
				break;
			case 'AddChat':
				update({ hasChat: true });
				break;
			case 'RenameConversation':
			case 'SetAutomaticTitle':
				update({ title: args.title });
				break;
			case 'UpdateConversation':
				update(toGuidN(info?.projectId) === toGuidN(args.projectId)
					? { title: args.title }
					: { title: args.title, projectId: args.projectId ?? null, position: null });
				break;
			case 'SetPinned':
				update({ isPinned: Boolean(args.isPinned) });
				break;
			case 'DeleteConversation':
				state.conversations.delete(id);
				state.working.delete(id);
				if (state.chat?.id === id) {
					closeChat();
				}
				break;
			case 'SaveDraft':
			case 'SetTaskCheckOff':
			case 'SaveBackendSession':
			case 'SetDirectory':
			case 'SetWorktree':
			case 'ReleaseWorktree':
				break;
			default:
				requestSync();
				break;
		}
	}
	renderListSoon();
	if (state.chat) {
		renderHeader();
	}
}

// ---------- Chats ----------

// A new chat's seq of -1 makes its first attach always carry the messages.
function createChat(id) {
	return { id, seq: -1, attempt: 0, messages: [], tools: new Map(), intents: {}, session: null, attached: false, buffer: null, missing: false, composer: '', lastSent: '', inputs: new Map(), picks: new Map(), open: new Set() };
}

function openChat(id) {
	if (state.chat?.id === id) {
		return;
	}
	motion.pending = 'push';
	state.openedHere = true;
	location.hash = 'chat=' + id;
}

// Goes back to the list: through the history when this page opened the chat, else by replacing the entry, which keeps Back from leaving the page when
// the chat was opened from a notification.
function closeChat(animate = true) {
	if (!location.hash.startsWith('#chat=')) {
		return;
	}
	motion.pending = animate ? 'pop' : '';
	if (state.openedHere) {
		state.openedHere = false;
		history.back();
		return;
	}
	history.replaceState(null, '', location.pathname + location.search);
	route();
}

function route() {
	const match = /^#chat=([0-9a-f]{32})$/i.exec(location.hash);
	const id = match ? match[1].toLowerCase() : null;
	if (!id) {
		state.openedHere = false;
	}
	if (state.chat && state.chat.id !== id) {
		leaveChat();
	}
	if (id && !state.chat) {
		state.chat = state.chats.get(id) ?? createChat(id);
		state.chats.delete(id);
		if (state.connected && !document.hidden) {
			attachChat(state.chat);
		}
	}
	render();
}

function leaveChat() {
	const chat = state.chat;
	state.chat = null;
	view.chatId = null;
	view.parts = null;
	swipe.close();
	if (chat.attached && state.rpc) {
		state.rpc.request('detach', { ch: chat.id }).catch(() => {});
	}
	chat.attached = false;
	chat.buffer = null;
	state.chats.set(chat.id, chat);
	while (state.chats.size > CACHED_CHATS) {
		state.chats.delete(state.chats.keys().next().value);
	}
}

// Attaches the open chat: its pushes wait in a buffer until the answer and any further transcript pages are in. A newer attach or a detach
// meanwhile makes this one stale, so its answer changes nothing.
async function attachChat(chat) {
	const attempt = ++chat.attempt;
	chat.buffer = [];
	chat.attached = false;
	try {
		const rpc = state.rpc;
		const answer = await rpc.request('attach', { ch: chat.id, since: chat.seq });
		if (Array.isArray(answer.messages)) {
			for (let page = 1; page < (answer.pages ?? 1); page++) {
				// A newer attach or a detach drops the host's pages, so a stale attach stops asking for them.
				if (chat.attempt !== attempt) {
					return;
				}
				const more = await rpc.request('attach.page', { ch: chat.id, page });
				answer.messages.push(...(more.messages ?? []));
			}
		}
		if (chat.attempt !== attempt) {
			return;
		}
		if (state.chat !== chat) {
			state.rpc?.request('detach', { ch: chat.id }).catch(() => {});
			return;
		}
		if (Array.isArray(answer.messages)) {
			chat.messages = answer.messages;
		}
		chat.session = answer.state ?? null;
		chat.tools = new Map(Object.entries(answer.tools ?? {}));
		chat.intents = answer.intents ?? {};
		chat.seq = answer.seq ?? 0;
		chat.missing = false;
		const buffered = chat.buffer ?? [];
		chat.buffer = null;
		chat.attached = true;
		for (const frame of buffered) {
			if ((frame.seq ?? 0) > chat.seq) {
				applyChatPush(chat, frame);
			}
		}
		renderChat();
	} catch (error) {
		if (chat.attempt !== attempt) {
			return;
		}
		chat.buffer = null;
		if (state.chat !== chat) {
			return;
		}
		if (error.code === 'unknown-chat') {
			chat.missing = true;
			renderChat();
		} else if (error.code !== 'closed') {
			showBanner(error.message, true);
		}
	}
}

function applyChatPush(chat, frame) {
	if (typeof frame.seq === 'number') {
		if (frame.seq <= chat.seq) {
			return;
		}
		chat.seq = frame.seq;
	}
	switch (frame.t) {
		case 'state':
			chat.session = frame.s ?? null;
			renderSession();
			break;
		case 'msg':
			updateMessage(chat, frame.m);
			break;
		case 'msgs':
			chat.messages = Array.isArray(frame.m) ? frame.m : [];
			renderTranscript();
			break;
		case 'tool':
			if (frame.f == null) {
				chat.tools.delete(frame.id);
			} else {
				chat.tools.set(frame.id, frame.f);
			}
			refreshToolLine(chat, frame.id);
			break;
		case 'evt':
			applyEvent(chat, frame.e ?? {});
			break;
	}
}

function applyEvent(chat, event) {
	const args = Array.isArray(event.args) ? event.args : [];
	switch (event.name) {
		case 'PromptRefused':
			restoreComposer(chat, chat.lastSent);
			showBanner('Omp did not take the message.', true);
			break;
		case 'InterjectRefused':
		case 'UnqueueRestored':
		case 'EditorTextRequested':
			restoreComposer(chat, typeof args[0] === 'string' ? args[0] : '');
			break;
		case 'Cleared':
			chat.tools.clear();
			break;
	}
}

function callChat(chat, method, args = []) {
	if (!state.rpc) {
		return Promise.reject(new RemoteError('closed', 'Not connected to the host.'));
	}
	return state.rpc.request('call', { ch: chat.id, m: method, a: args }).then(answer => answer.r);
}

function reportFailure(error) {
	showBanner(error.message, true);
}

async function startChat(projectId, profile) {
	if (!state.rpc) {
		return;
	}
	const id = newGuid();
	const args = {
		id: toGuidD(id), createdAt: new Date().toISOString(), profile, projectId: projectId ? toGuidD(projectId) : null, title: 'New chat', hasChat: true,
	};
	try {
		await state.rpc.request('store', { op: { s: 'conversations', op: 'CreateConversation', a: args } });
		applyStoreOp({ s: 'conversations', op: 'CreateConversation', a: args });
		openChat(id);
	} catch (error) {
		reportFailure(error);
	}
}

// ---------- Notifications ----------

const canPush = () => 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window;

async function subscribePush() {
	const rpc = state.rpc;
	if (!rpc) {
		throw new RemoteError('closed', 'Not connected to the host.');
	}
	const registration = await navigator.serviceWorker.ready;
	const { key } = await rpc.request('push.key');
	const serverKey = decodeBase64Url(key);
	let subscription = await registration.pushManager.getSubscription();
	if (subscription && !sameBytes(subscription.options?.applicationServerKey, serverKey)) {
		await subscription.unsubscribe();
		subscription = null;
	}
	subscription ??= await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: serverKey });
	const json = subscription.toJSON();
	await rpc.request('push.subscribe', { endpoint: json.endpoint, p256dh: json.keys.p256dh, auth: json.keys.auth });
	if (state.rpc !== rpc) {
		return;
	}
	state.pushOn = true;
	renderHeader();
}

async function enablePush() {
	try {
		if (await Notification.requestPermission() !== 'granted') {
			showBanner('Notifications are blocked for this page in the browser settings.', true);
			return;
		}
		await subscribePush();
		showBanner(null);
	} catch (error) {
		reportFailure(error);
	}
}

// Sends the subscription again on each connect, so the host has it even after it lost it.
function refreshPush() {
	if (canPush() && Notification.permission === 'granted') {
		subscribePush().catch(() => {});
	}
}

// ---------- Markdown ----------

const escapeHtml = text => String(text).replace(/[&<>"']/g, character => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[character]);

// Links open only http and https pages; any other scheme (javascript:, data:, mailto:, file:) stays text.
const isSafeUrl = url => /^https?:\/\//i.test(url);

function formatText(text) {
	return escapeHtml(text)
		.replace(/\*\*(?=\S)([\s\S]*?\S)\*\*/g, '<strong>$1</strong>')
		.replace(/__(?=\S)([\s\S]*?\S)__/g, '<strong>$1</strong>')
		.replace(/(^|[^*\w])\*(?=\S)([^*]*?\S)\*(?![*\w])/g, '$1<em>$2</em>')
		.replace(/(^|[^_\w])_(?=\S)([^_]*?\S)_(?![_\w])/g, '$1<em>$2</em>')
		.replace(/~~(?=\S)([\s\S]*?\S)~~/g, '<del>$1</del>');
}

function renderLinks(text) {
	const pattern = /\[([^\]\n]+)\]\(\s*<?([^)\s>]+)>?(?:\s+"[^"]*")?\s*\)|(https?:\/\/[^\s<>()]*[^\s<>().,;:!?'"\]])/g;
	let html = '';
	let last = 0;
	for (const match of text.matchAll(pattern)) {
		html += formatText(text.slice(last, match.index));
		const url = match[2] ?? match[3];
		const label = match[1] !== undefined ? formatText(match[1]) : escapeHtml(url);
		html += isSafeUrl(url) ? `<a href="${escapeHtml(url)}" target="_blank" rel="noopener noreferrer">${label}</a>` : label;
		last = match.index + match[0].length;
	}
	return html + formatText(text.slice(last));
}

function renderInline(text) {
	let html = '';
	let last = 0;
	for (const match of text.matchAll(/(`+)([^`]|[^`][\s\S]*?[^`])\1(?!`)/g)) {
		html += renderLinks(text.slice(last, match.index));
		const code = /^ .* $/s.test(match[2]) ? match[2].slice(1, -1) : match[2];
		html += '<code>' + escapeHtml(code) + '</code>';
		last = match.index + match[0].length;
	}
	return html + renderLinks(text.slice(last));
}

const renderLines = lines => renderInline(lines.join('\n')).replace(/\n/g, '<br>');

const tableDivider = /^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$/;

function splitRow(line) {
	return line.trim().replace(/^\|/, '').replace(/\|$/, '').split('|').map(cell => cell.trim());
}

// A Markdown subset: paragraphs, headings, fenced code, lists, quotes, tables, rules, inline code, emphasis and links. Raw HTML stays text.
function renderMarkdown(source) {
	const lines = String(source).replace(/\r\n?/g, '\n').split('\n');
	const out = [];
	let paragraph = [];
	let list = null;
	const flushParagraph = () => {
		if (paragraph.length > 0) {
			out.push('<p>' + renderLines(paragraph) + '</p>');
			paragraph = [];
		}
	};
	const flushList = () => {
		if (list) {
			const tag = list.ordered ? 'ol' : 'ul';
			const start = list.ordered && list.start !== 1 ? ` start="${list.start}"` : '';
			out.push(`<${tag}${start}>` + list.items.map(item => '<li>' + renderLines(item) + '</li>').join('') + `</${tag}>`);
			list = null;
		}
	};
	const flush = () => {
		flushParagraph();
		flushList();
	};

	for (let index = 0; index < lines.length; index++) {
		const line = lines[index];
		const fence = /^\s{0,3}(`{3,}|~{3,})/.exec(line);
		if (fence) {
			flush();
			const body = [];
			index++;
			while (index < lines.length && !lines[index].trimStart().startsWith(fence[1])) {
				body.push(lines[index++]);
			}
			out.push('<pre><code>' + escapeHtml(body.join('\n')) + '</code></pre>');
			continue;
		}
		if (!line.trim()) {
			flush();
			continue;
		}
		const heading = /^\s{0,3}(#{1,6})\s+(.*?)(\s+#+)?\s*$/.exec(line);
		if (heading) {
			flush();
			out.push(`<h${heading[1].length}>${renderInline(heading[2])}</h${heading[1].length}>`);
			continue;
		}
		if (/^\s{0,3}([-*_])(\s*\1){2,}\s*$/.test(line)) {
			flush();
			out.push('<hr>');
			continue;
		}
		const item = /^\s*(?:[-*+]|(\d{1,9})[.)])\s+(.*)$/.exec(line);
		if (item) {
			flushParagraph();
			const ordered = item[1] !== undefined;
			if (!list || list.ordered !== ordered) {
				flushList();
				list = { ordered, start: ordered ? Number(item[1]) : 1, items: [] };
			}
			list.items.push([item[2]]);
			continue;
		}
		if (list && /^\s{2,}\S/.test(line)) {
			list.items.at(-1).push(line.trim());
			continue;
		}
		if (/^\s{0,3}>/.test(line)) {
			flush();
			const body = [];
			while (index < lines.length && /^\s{0,3}>/.test(lines[index])) {
				body.push(lines[index++].replace(/^\s{0,3}>\s?/, ''));
			}
			index--;
			out.push('<blockquote>' + renderMarkdown(body.join('\n')) + '</blockquote>');
			continue;
		}
		if (line.includes('|') && index + 1 < lines.length && tableDivider.test(lines[index + 1])) {
			flush();
			const head = splitRow(line);
			const rows = [];
			index += 2;
			while (index < lines.length && lines[index].includes('|') && lines[index].trim()) {
				rows.push(splitRow(lines[index++]));
			}
			index--;
			out.push('<table><thead><tr>' + head.map(cell => '<th>' + renderInline(cell) + '</th>').join('') + '</tr></thead><tbody>'
				+ rows.map(row => '<tr>' + head.map((_, column) => '<td>' + renderInline(row[column] ?? '') + '</td>').join('') + '</tr>').join('')
				+ '</tbody></table>');
			continue;
		}
		flushList();
		paragraph.push(line.trim());
	}
	flush();
	return out.join('');
}

// ---------- DOM helpers ----------

const icons = {
	back: '<svg viewBox="0 0 12 20"><path d="M10 2 2 10l8 8"/></svg>',
	bell: '<svg viewBox="0 0 24 24"><path d="M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9"/><path d="M10.3 21a1.94 1.94 0 0 0 3.4 0"/></svg>',
	compose: '<svg viewBox="0 0 24 24"><path d="M11 4H6a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-5"/><path d="M17.6 3.4a2 2 0 0 1 2.9 2.9L12 14.8l-3.6.8.8-3.6z"/></svg>',
	plus: '<svg viewBox="0 0 24 24"><path d="M12 5v14M5 12h14"/></svg>',
	send: '<svg viewBox="0 0 24 24"><path d="M12 19V5M6 11l6-6 6 6"/></svg>',
	stop: '<svg viewBox="0 0 24 24"><rect x="7" y="7" width="10" height="10" rx="2"/></svg>',
	search: '<svg viewBox="0 0 24 24"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg>',
	chevron: '<svg viewBox="0 0 8 14"><path d="m1.5 1.5 5 5.5-5 5.5"/></svg>',
	down: '<svg viewBox="0 0 24 24"><path d="M12 5v14M6 13l6 6 6-6"/></svg>',
	pin: '<svg viewBox="0 0 24 24"><path d="M12 16v6M8 3h8l-1 7 3 3v3H6v-3l3-3z"/></svg>',
};

function element(tag, attributes = {}, ...children) {
	const node = document.createElement(tag);
	for (const [name, value] of Object.entries(attributes)) {
		if (value === null || value === undefined || value === false) {
			continue;
		}
		if (name.startsWith('on')) {
			node.addEventListener(name.slice(2), value);
		} else if (name === 'html') {
			node.innerHTML = value;
		} else if (value === true) {
			node.setAttribute(name, '');
		} else {
			node.setAttribute(name, value);
		}
	}
	node.append(...children.flat().filter(child => child !== null && child !== undefined && child !== false));
	return node;
}

// Replaces a node's children, leaving out the parts a condition dropped.
function fill(node, ...children) {
	node.replaceChildren(...children.flat().filter(child => child !== null && child !== undefined && child !== false));
}

function markdownBlock(text) {
	return element('div', { class: 'markdown', html: renderMarkdown(text) });
}

const $ = id => document.getElementById(id);

let toastTimer = 0;

// A small capsule under the bar: errors fade after a while, the connection's own notes stay until it changes them.
function showBanner(text, isError = false) {
	const toast = $('toast');
	clearTimeout(toastTimer);
	toast.classList.toggle('on', Boolean(text));
	toast.classList.toggle('error', Boolean(text) && isError);
	if (!text) {
		return;
	}
	toast.textContent = text;
	if (isError) {
		toastTimer = setTimeout(() => toast.classList.remove('on'), 5000);
	}
}

function formatAge(value) {
	const time = Date.parse(value);
	if (Number.isNaN(time)) {
		return '';
	}
	const minutes = Math.floor((Date.now() - time) / 60000);
	if (minutes < 1) {
		return 'now';
	}
	if (minutes < 60) {
		return minutes + 'm';
	}
	if (minutes < 60 * 24) {
		return Math.floor(minutes / 60) + 'h';
	}
	if (minutes < 60 * 24 * 7) {
		return Math.floor(minutes / 1440) + 'd';
	}
	return new Date(time).toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
}

const findProject = id => state.projects.find(project => toGuidN(project.id) === toGuidN(id)) ?? null;

const plural = (count, one, many) => `${count} ${count === 1 ? one : many}`;

// ---------- Theme ----------

// The host's colors, as Loom on the PC paints them: the theme picked there, with theme.json over it.
const themeTokens = ['canvas', 'panel', 'raised', 'hover', 'text', 'muted', 'border', 'divider', 'accent', 'attention', 'success', 'error',
	'red', 'green', 'yellow', 'blue', 'magenta', 'cyan'];
const isHexColor = value => typeof value === 'string' && /^#[0-9a-f]{6}$/i.test(value);

function applyTheme(theme) {
	if (!theme || typeof theme !== 'object') {
		return;
	}
	const root = document.documentElement;
	for (const token of themeTokens) {
		if (isHexColor(theme[token])) {
			root.style.setProperty('--' + token, theme[token]);
		}
	}
	if (isHexColor(theme.canvas)) {
		// The status bar and the keyboard follow the canvas: dark text and keys on a light theme.
		const [red, green, blue] = [1, 3, 5].map(index => parseInt(theme.canvas.slice(index, index + 2), 16));
		const scheme = 0.2126 * red + 0.7152 * green + 0.0722 * blue > 140 ? 'light' : 'dark';
		root.style.colorScheme = scheme;
		document.querySelector('meta[name="color-scheme"]').content = scheme;
		document.querySelector('meta[name="theme-color"]').content = theme.canvas;
	}
}

// Keeps the host's colors in its record, so the page opens in them before it connects.
async function keepTheme(theme) {
	const hostId = state.hostId;
	const host = hostId && theme ? await readSaved(hostKey(hostId)) : null;
	if (host && JSON.stringify(host.theme) !== JSON.stringify(theme)) {
		await writeSaved(hostKey(hostId), { ...host, theme });
	}
}

// ---------- Pages and motion ----------

const view = { home: '', chatId: null, nodes: new Map(), dialogKey: '', composerMode: '', parts: null, stuck: true, fleet: null, profiles: null, groups: null };

// The push or pop the page itself started; a browser's own back gesture already animates, so its navigation shows at once.
const motion = { pending: '' };

const canAnimate = () => typeof Element.prototype.animate === 'function' && !window.matchMedia('(prefers-reduced-motion: reduce)').matches;

// A home screen app on an iPhone has no back gesture of its own; in a browser tab the browser's gesture goes back instead.
const ownsBackGesture = () => navigator.standalone === true;

const SLIDE_MS = 380;
const SLIDE_EASING = 'cubic-bezier(0.32, 0.72, 0, 1)';

// Moves the chat page between hidden (0) and shown (1): the list slides a third under it and dims, as a navigation stack does.
function slide(from, to, duration = SLIDE_MS) {
	const chatPage = $('chat-page');
	const shade = $('shade');
	chatPage.hidden = false;
	shade.hidden = false;
	const options = { duration, easing: SLIDE_EASING, fill: 'forwards' };
	const animations = [
		chatPage.animate([{ transform: `translateX(${(1 - from) * 100}%)` }, { transform: `translateX(${(1 - to) * 100}%)` }], options),
		$('list-page').animate([{ transform: `translateX(${-30 * from}%)` }, { transform: `translateX(${-30 * to}%)` }], options),
		shade.animate([{ opacity: 0.35 * from }, { opacity: 0.35 * to }], options),
	];
	return Promise.all(animations.map(animation => animation.finished)).then(() => {
		animations.forEach(animation => animation.cancel());
		shade.hidden = true;
		chatPage.hidden = to === 0;
	}, () => {});
}

function showChatPage(show) {
	const chatPage = $('chat-page');
	const kind = motion.pending;
	motion.pending = '';
	$('list-page').inert = show;
	chatPage.inert = !show;
	if (chatPage.hidden === !show) {
		return;
	}
	if (kind && canAnimate()) {
		slide(show ? 0 : 1, show ? 1 : 0);
	} else {
		chatPage.hidden = !show;
	}
}

// Follows a finger from the screen's left edge back to the list, and finishes the way it was flung.
function watchBackGesture() {
	const chatPage = $('chat-page');
	let drag = null;
	const follow = progress => {
		chatPage.style.transform = `translateX(${progress * 100}%)`;
		$('list-page').style.transform = `translateX(${-30 * (1 - progress)}%)`;
		$('shade').style.opacity = String(0.35 * (1 - progress));
	};
	const release = () => {
		chatPage.style.transform = '';
		$('list-page').style.transform = '';
		$('shade').style.opacity = '';
	};
	chatPage.addEventListener('touchstart', event => {
		const touch = event.touches[0];
		if (!ownsBackGesture() || !canAnimate() || event.touches.length !== 1 || touch.clientX > 24 || !state.chat) {
			return;
		}
		drag = { x: touch.clientX, y: touch.clientY, progress: 0, velocity: 0, time: event.timeStamp, active: false };
	}, { passive: true });
	chatPage.addEventListener('touchmove', event => {
		if (!drag) {
			return;
		}
		const touch = event.touches[0];
		const dx = touch.clientX - drag.x;
		const dy = touch.clientY - drag.y;
		if (!drag.active) {
			if (Math.abs(dy) > Math.abs(dx) && Math.abs(dy) > 8) {
				drag = null;
				return;
			}
			if (dx < 8) {
				return;
			}
			drag.active = true;
			$('shade').hidden = false;
		}
		event.preventDefault();
		const progress = Math.max(0, Math.min(1, dx / chatPage.clientWidth));
		const elapsed = Math.max(1, event.timeStamp - drag.time);
		drag.velocity = (progress - drag.progress) * chatPage.clientWidth / elapsed;
		drag.progress = progress;
		drag.time = event.timeStamp;
		follow(progress);
	}, { passive: false });
	const end = () => {
		const done = drag;
		drag = null;
		if (!done?.active) {
			return;
		}
		release();
		const back = done.progress > 0.4 || done.velocity > 0.5;
		const shown = 1 - done.progress;
		slide(shown, back ? 0 : 1, SLIDE_MS * (back ? shown : done.progress) + 80).then(() => {
			if (back) {
				closeChat(false);
			}
		});
	};
	chatPage.addEventListener('touchend', end);
	chatPage.addEventListener('touchcancel', end);
}

// Follows the visible part of the screen, so the composer sits on the keyboard and the safe area under it is dropped while it shows.
function watchViewport() {
	const viewport = window.visualViewport;
	if (!viewport) {
		return;
	}
	const update = () => {
		const root = document.documentElement;
		root.style.setProperty('--app-height', viewport.height + 'px');
		root.style.setProperty('--app-top', viewport.offsetTop + 'px');
		root.classList.toggle('keyboard', window.innerHeight - viewport.height > 120);
	};
	viewport.addEventListener('resize', update);
	viewport.addEventListener('scroll', update);
	update();
}

// ---------- Rendering ----------

function render() {
	renderHeader();
	if (!window.isSecureContext || !crypto.subtle) {
		showChatPage(false);
		return renderNotice('insecure', 'Loom needs a secure page',
			'The web client encrypts everything with WebCrypto, which browsers allow only over HTTPS or on localhost. Open it through tailscale serve, the relay, or funnel.');
	}
	if (state.pairing) {
		showChatPage(false);
		return renderPairing();
	}
	if (!state.ready) {
		showChatPage(false);
		return renderNotice('loading', '', '');
	}
	if (!state.paired) {
		showChatPage(false);
		return renderNotice('unpaired', state.revoked ? 'This device is not paired' : 'Pair with Loom',
			(state.revoked ? 'The host says this device is not paired. Pair again to replace it. ' : '')
			+ 'On the PC running Loom, open Remote access and choose Connect a device. Scan the code with this device, or paste its link here.',
			renderLinkForm());
	}
	renderList();
	if (state.chat) {
		renderChat();
	}
	showChatPage(Boolean(state.chat));
}

function renderNotice(kind, title, text, ...extra) {
	view.home = kind;
	$('home').replaceChildren(element('div', { class: 'notice' },
		element('img', { class: 'app-icon', src: 'icon.png', alt: '' }),
		title ? element('h2', {}, title) : null,
		text ? element('p', {}, text) : null,
		...extra));
}

function renderHeader() {
	const chat = state.chat;
	const info = chat ? state.conversations.get(chat.id) : null;
	const listing = state.paired && !state.pairing && window.isSecureContext;
	$('notify').hidden = !(listing && state.connected && canPush());
	$('notify').classList.toggle('on', state.pushOn);
	$('notify').setAttribute('aria-label', state.pushOn ? 'Notifications are on' : 'Turn on notifications');
	$('new-chat').hidden = !(listing && state.connected && canControl());
	document.title = chat && info ? info.title + ' · Loom' : 'Loom';
	if (!chat) {
		return;
	}
	const project = info ? findProject(info.projectId) : null;
	const model = chat.session?.connectedModel ? chat.session.connectedModel.split('/').at(-1) : '';
	$('title').textContent = info?.title || 'Chat';
	$('subtitle').textContent = [project?.name, state.connected ? model : (state.everConnected ? 'Reconnecting…' : 'Connecting…')].filter(Boolean).join(' · ');
	$('busy').hidden = !chat.session?.isBusy;
}

// The form that takes a pairing link pasted from Remote access: loom://pair#…, a web address with #pair=…, or the payload alone.
function renderLinkForm() {
	const input = element('input', { type: 'text', placeholder: 'loom://pair#…', autocomplete: 'off', autocapitalize: 'off', spellcheck: 'false', 'aria-label': 'Pairing link' });
	const button = element('button', { class: 'primary', type: 'submit' }, 'Continue');
	return element('form', {
		class: 'form',
		onsubmit: async event => {
			event.preventDefault();
			const text = input.value.trim();
			const marker = ['loom://pair#', '#pair='].map(prefix => [prefix, text.indexOf(prefix)]).find(([, index]) => index >= 0);
			const payload = marker ? text.slice(marker[1] + marker[0].length) : text;
			state.pairing = payload ? await readPairingLink(payload) : null;
			state.pairError = '';
			if (!state.pairing) {
				showBanner('That is not a Loom pairing link. Copy the link Remote access shows under the code.', true);
				return;
			}
			render();
		},
	}, element('label', { class: 'field-label' }, 'Pairing link', input), button);
}

function renderPairing() {
	view.home = 'pair';
	const name = element('input', { type: 'text', value: guessDeviceName(), maxlength: '100', 'aria-label': 'Device name' });
	const button = element('button', { class: 'primary', type: 'submit' }, 'Pair');
	const error = element('p', { class: 'error', role: 'alert' }, state.pairError);
	const form = element('form', {
		class: 'form',
		onsubmit: async event => {
			event.preventDefault();
			button.disabled = true;
			button.textContent = 'Pairing…';
			try {
				await pairDevice(state.pairing, name.value.trim() || guessDeviceName());
				state.pairing = null;
				state.pairError = '';
				state.paired = true;
				state.revoked = false;
				// The page talks to the host it just paired with from now on, whichever it showed before.
				dropHost();
				render();
				connect();
			} catch (failure) {
				state.pairError = failure.message;
				render();
			}
		},
	}, element('label', { class: 'field-label' }, 'Name this device', name), button);
	$('home').replaceChildren(element('div', { class: 'notice' },
		element('img', { class: 'app-icon', src: 'icon.png', alt: '' }),
		element('h2', {}, 'Pair with Loom'),
		element('p', {}, 'This device gets its own key and can then open the host\'s chats, with what the code allows: full control, or view only until you allow control in Remote access.'),
		form,
		state.pairError ? error : null));
}

function sortChats(items) {
	return items.sort((left, right) => {
		if (Boolean(left.isPinned) !== Boolean(right.isPinned)) {
			return left.isPinned ? -1 : 1;
		}
		const leftPlaced = typeof left.position === 'number';
		const rightPlaced = typeof right.position === 'number';
		if (leftPlaced !== rightPlaced) {
			return leftPlaced ? 1 : -1;
		}
		if (leftPlaced) {
			return left.position - right.position;
		}
		return Date.parse(right.createdAt || right.updatedAt) - Date.parse(left.createdAt || left.updatedAt);
	});
}

let listTimer = 0;

function renderListSoon() {
	if (view.home !== 'list' || listTimer) {
		return;
	}
	listTimer = requestAnimationFrame(() => {
		listTimer = 0;
		renderList();
	});
}

// The fleet at a glance under the large title: who needs you, what runs, and the host.
function renderFleet() {
	const known = id => state.conversations.get(id)?.hasChat !== false && state.conversations.has(id);
	const waiting = [...state.waiting].filter(known).length;
	const running = [...state.working].filter(known).length;
	fill(view.fleet,
		!state.connected ? element('span', { class: 'fleet-item' }, element('span', { class: 'spinner small' }), state.everConnected ? 'Reconnecting' : 'Connecting') : null,
		waiting > 0 ? element('span', { class: 'fleet-item waiting' }, element('span', { class: 'status waiting' }), `${waiting} need${waiting === 1 ? 's' : ''} you`) : null,
		running > 0 ? element('span', { class: 'fleet-item working' }, element('span', { class: 'status working' }), `${running} running`) : null,
		state.connected && waiting === 0 && running === 0 ? element('span', { class: 'fleet-item' }, 'All quiet') : null,
		state.hostName ? element('span', { class: 'fleet-item host' }, state.hostName + (state.connected && !canControl() ? ' · view only' : '')) : null);
}

function renderList() {
	if (!state.paired || state.pairing) {
		return;
	}
	const home = $('home');
	if (view.home !== 'list') {
		// The search field stays while the list changes under it, so typing keeps its focus.
		view.home = 'list';
		view.fleet = element('div', { class: 'fleet' });
		view.profiles = element('div', { class: 'segmented', role: 'tablist' });
		view.groups = element('div', { class: 'groups' });
		const input = element('input', { type: 'search', placeholder: 'Search', 'aria-label': 'Search chats', autocomplete: 'off', autocorrect: 'off', spellcheck: 'false', enterkeyhint: 'search' });
		input.value = state.search;
		input.addEventListener('input', () => {
			state.search = input.value;
			renderList();
		});
		input.addEventListener('keydown', event => {
			if (event.key === 'Enter') {
				input.blur();
			}
		});
		home.replaceChildren(element('div', { class: 'column' },
			element('h1', { class: 'large-title' }, 'Loom'),
			view.fleet,
			element('label', { class: 'search' }, element('span', { class: 'search-icon', html: icons.search }), input),
			view.profiles,
			view.groups));
	}
	renderFleet();

	const chats = [...state.conversations.values()].filter(info => info.hasChat !== false);
	const profiles = listProfiles();
	const profile = currentProfile();
	view.profiles.hidden = profiles.length < 2;
	view.profiles.replaceChildren(...profiles.map(item => element('button', {
		type: 'button', role: 'tab', class: item === profile ? 'on' : null, 'aria-selected': String(item === profile),
		onclick: () => {
			state.profile = item;
			localStorage.setItem(profileKey(state.hostId), item);
			renderList();
		},
	}, item)));

	const query = state.search.trim().toLowerCase();
	const matches = info => !query || (info.title || 'New chat').toLowerCase().includes(query)
		|| (findProject(info.projectId)?.name ?? '').toLowerCase().includes(query);
	const waiting = chats.filter(info => state.waiting.has(toGuidN(info.id)) && matches(info));
	const mine = chats.filter(info => info.profile === profile && !state.waiting.has(toGuidN(info.id)) && matches(info));
	const control = canControl() && state.connected;
	const groups = [];
	if (waiting.length > 0) {
		groups.push({ id: undefined, name: 'Needs you', items: waiting, showProject: true });
	}
	const known = new Set();
	for (const project of state.projects.filter(item => item.profile === profile)) {
		const id = toGuidN(project.id);
		known.add(id);
		groups.push({ id, name: project.name, items: mine.filter(info => toGuidN(info.projectId) === id) });
	}
	groups.push({ id: null, name: 'Chats', items: mine.filter(info => !known.has(toGuidN(info.projectId))) });

	const shown = groups.filter(group => group.items.length > 0 || (!query && group.id !== undefined && (group.id !== null || groups.length === 1)));
	fill(view.groups,
		...shown.map(group => element('section', { class: 'group' + (group.id === undefined ? ' urgent' : '') },
			element('div', { class: 'group-head' },
				element('span', {}, group.name),
				control && group.id !== undefined ? element('button', { class: 'bar-button small', type: 'button', 'aria-label': `New chat in ${group.name}`, html: icons.plus, onclick: () => startChat(group.id, profile) }) : null),
			group.items.length > 0
				? element('div', { class: 'cells' }, sortChats(group.items).map(info => buildChatRow(info, group.showProject, control)))
				: element('div', { class: 'cells empty' }, element('div', { class: 'cell static' }, element('span', { class: 'detail' }, 'No chats yet'))))),
		query && shown.length === 0 ? element('p', { class: 'empty-note' }, 'No chats match.') : null,
		renderBrowserTabs(),
		!state.connected && state.conversations.size === 0 ? element('p', { class: 'empty-note' }, 'Connecting to the host…') : null);
}

function buildChatRow(info, showProject, control) {
	const id = toGuidN(info.id);
	const working = state.working.has(id);
	const waiting = state.waiting.has(id);
	const project = showProject ? findProject(info.projectId) : null;
	const detail = waiting ? (project ? project.name + ' · ' : '') + 'Needs you' : working ? 'Working…' : project?.name ?? '';
	const mark = info.isPinned && !waiting && !working
		? element('span', { class: 'status pinned', html: icons.pin })
		: element('span', { class: 'status' + (waiting ? ' waiting' : working ? ' working' : '') });
	const row = element('button', {
		class: 'cell', type: 'button',
		onclick: () => {
			if (!swipe.consume(row)) {
				openChat(id);
			}
		},
	},
	mark,
	element('span', { class: 'lines' },
		element('span', { class: 'title' }, info.title || 'New chat'),
		detail ? element('span', { class: 'detail' + (waiting ? ' waiting' : '') }, detail) : null),
	element('span', { class: 'meta' }, formatAge(info.updatedAt), element('span', { class: 'chevron', html: icons.chevron })));
	if (!control) {
		return row;
	}
	return swipe.wrap(row, info.isPinned ? 'Unpin' : 'Pin', () => setPinned(info, !info.isPinned));
}

async function setPinned(info, isPinned) {
	if (!state.rpc) {
		return;
	}
	const op = { s: 'conversations', op: 'SetPinned', a: { id: info.id, isPinned } };
	try {
		await state.rpc.request('store', { op });
		applyStoreOp(op);
	} catch (error) {
		reportFailure(error);
	}
}

// Rows slide left under a finger to show their action, as in a phone's lists; a tap anywhere else closes the open one.
const swipe = {
	open: null,
	width: 88,
	wrap(row, label, action) {
		const holder = element('div', { class: 'swipe' },
			element('button', { type: 'button', class: 'swipe-action', onclick: () => {
				swipe.close();
				action();
			} }, label),
			row);
		let drag = null;
		const place = offset => row.style.transform = offset ? `translateX(${offset}px)` : '';
		row.addEventListener('touchstart', event => {
			const touch = event.touches[0];
			if (swipe.open && swipe.open !== row) {
				swipe.close();
			}
			drag = { x: touch.clientX, y: touch.clientY, base: swipe.open === row ? -swipe.width : 0, offset: 0, active: false };
		}, { passive: true });
		row.addEventListener('touchmove', event => {
			if (!drag) {
				return;
			}
			const touch = event.touches[0];
			const dx = touch.clientX - drag.x;
			if (!drag.active) {
				if (Math.abs(touch.clientY - drag.y) > Math.abs(dx)) {
					drag = null;
					return;
				}
				if (Math.abs(dx) < 8) {
					return;
				}
				drag.active = true;
				row.classList.add('dragging');
			}
			event.preventDefault();
			drag.offset = Math.min(0, Math.max(-swipe.width * 1.4, drag.base + dx));
			place(drag.offset);
		}, { passive: false });
		row.addEventListener('touchend', () => {
			const done = drag;
			drag = null;
			if (!done?.active) {
				return;
			}
			row.classList.remove('dragging');
			row.swiped = true;
			const open = done.offset < -swipe.width / 2;
			place(open ? -swipe.width : 0);
			swipe.open = open ? row : swipe.open === row ? null : swipe.open;
		});
		row.close = () => place(0);
		return holder;
	},
	close() {
		swipe.open?.close();
		swipe.open = null;
	},
	// A tap that ends a swipe, or closes an open row, does not open the chat.
	consume(row) {
		if (row.swiped) {
			row.swiped = false;
			return true;
		}
		if (swipe.open) {
			swipe.close();
			return true;
		}
		return false;
	},
};

// The session's browser tabs, read-only: like a phone in Tern, this page has no browser, so the pages open in Loom on a computer.
function renderBrowserTabs() {
	const tabs = [...state.browserTabs.values()].sort((left, right) => (left.order ?? 0) - (right.order ?? 0));
	if (tabs.length === 0) {
		return null;
	}
	return element('section', { class: 'group', 'aria-label': 'Browser tabs' },
		element('div', { class: 'group-head' }, element('span', {}, 'Browser tabs')),
		element('div', { class: 'cells' }, tabs.map(tab => element('div', { class: 'cell static', title: tab.url },
			element('span', { class: 'status' + (tab.loading ? ' working' : '') }),
			element('span', { class: 'lines' },
				element('span', { class: 'title' }, tab.title || tab.url || 'New tab'),
				element('span', { class: 'detail' }, formatTabHost(tab.url)))))),
		element('p', { class: 'group-foot' }, 'Open on a computer: pages show in Loom\u2019s Browser panel there.'));
}

function formatTabHost(url) {
	try {
		return new URL(url).host || url;
	} catch {
		return url ?? '';
	}
}

function renderChat() {
	const chat = state.chat;
	if (!chat) {
		return;
	}
	if (view.chatId !== chat.id) {
		view.chatId = chat.id;
		view.nodes = new Map();
		view.dialogKey = '';
		view.composerMode = '';
		view.stuck = true;
		$('transcript').replaceChildren();
		$('dialog').replaceChildren();
	}
	renderHeader();
	// The scopes are known once connected, and a view-only device gets a note instead of the composer.
	if (view.composerMode !== composerMode()) {
		buildComposer(chat);
	}
	renderTranscript();
	renderSession();
}

const isShowing = chat => Boolean(chat) && state.chat === chat && view.chatId === chat.id;

// The tool results by call id, so each tool call line shows its result and the result's own message is not shown apart.
function collectResults(messages) {
	const results = new Map();
	for (const message of messages) {
		const callId = message.role === 'toolResult' ? message.richContent?.toolCallId : null;
		if (callId) {
			results.set(callId, message);
		}
	}
	return results;
}

function collectCalls(messages) {
	const calls = new Set();
	for (const message of messages) {
		if (message.role === 'assistant' && Array.isArray(message.richContent?.content)) {
			for (const block of message.richContent.content) {
				if (block?.type === 'toolCall' && block.id) {
					calls.add(block.id);
				}
			}
		}
	}
	return calls;
}

function readContentText(content) {
	if (typeof content === 'string') {
		return content;
	}
	if (!Array.isArray(content)) {
		return '';
	}
	return content.map(block => block?.type === 'text' ? block.text ?? '' : block?.type === 'image' ? '[image]' : '').filter(Boolean).join('\n');
}

function isNearBottom(node) {
	return node.scrollHeight - node.scrollTop - node.clientHeight < 80;
}

function scrollToEnd() {
	const transcript = $('transcript');
	transcript.scrollTop = transcript.scrollHeight;
}

function renderTranscript() {
	const chat = state.chat;
	if (!isShowing(chat)) {
		return;
	}
	const transcript = $('transcript');
	const stick = view.stuck || isNearBottom(transcript) || transcript.childElementCount === 0;
	view.nodes = new Map();
	if (chat.missing) {
		transcript.replaceChildren(element('p', { class: 'empty-note' }, 'This chat no longer exists on the host.'));
		return;
	}
	const results = collectResults(chat.messages);
	const calls = collectCalls(chat.messages);
	transcript.replaceChildren(...chat.messages.map(message => {
		const node = buildMessage(chat, message, results, calls);
		view.nodes.set(message.id, node);
		return node;
	}));
	if (chat.messages.length === 0 && chat.attached) {
		transcript.append(element('p', { class: 'empty-note' }, canControl() ? 'Ask the agent anything.' : 'No messages yet.'));
	}
	if (stick) {
		scrollToEnd();
	}
}

function updateMessage(chat, message) {
	if (!message) {
		return;
	}
	const index = chat.messages.findIndex(item => item.id === message.id);
	if (index >= 0) {
		chat.messages[index] = message;
	} else {
		chat.messages.push(message);
	}
	if (!isShowing(chat)) {
		return;
	}
	const transcript = $('transcript');
	const stick = view.stuck || isNearBottom(transcript);
	const old = view.nodes.get(message.id);
	if (!old && view.nodes.size === 0) {
		// The first message replaces the empty chat's note.
		renderTranscript();
		return;
	}
	const node = buildMessage(chat, message, collectResults(chat.messages), collectCalls(chat.messages));
	if (old) {
		old.replaceWith(node);
	} else {
		transcript.append(node);
	}
	view.nodes.set(message.id, node);
	// A result shows in its call's line, so that line is built again.
	if (message.role === 'toolResult' && message.richContent?.toolCallId) {
		refreshToolLine(chat, message.richContent.toolCallId);
	}
	if (stick) {
		scrollToEnd();
	}
}

const isReadCall = block => block?.type === 'toolCall' && block.name === 'read';
const isBlankText = block => block?.type === 'text' && !block.text?.trim();

function buildMessage(chat, message, results, calls) {
	const rich = message.richContent && typeof message.richContent === 'object' ? message.richContent : null;
	const node = element('div', { class: 'message ' + (message.role === 'user' ? 'user' : 'other') });
	switch (message.role) {
		case 'user': {
			const text = rich && 'content' in rich ? readContentText(rich.content) : message.text;
			node.append(element('div', { class: 'bubble' }, text || message.text || ''));
			break;
		}
		case 'assistant': {
			if (Array.isArray(rich?.content)) {
				const blocks = rich.content;
				for (let index = 0; index < blocks.length; index++) {
					const block = blocks[index];
					if (isReadCall(block)) {
						// Reads in a row show as one group of file chips; blank text between them does not split it.
						const reads = [block];
						while (index + 1 < blocks.length && (isReadCall(blocks[index + 1]) || isBlankText(blocks[index + 1]))) {
							index++;
							if (isReadCall(blocks[index])) {
								reads.push(blocks[index]);
							}
						}
						node.append(reads.length > 1 ? buildReads(chat, reads, results) : buildTool(chat, block, results.get(block.id)));
					} else if (block?.type === 'text' && block.text?.trim()) {
						node.append(markdownBlock(block.text));
					} else if (block?.type === 'thinking' && block.thinking?.trim()) {
						node.append(buildThinking(chat, message.id + ':' + index, block.thinking));
					} else if (block?.type === 'toolCall') {
						node.append(buildTool(chat, block, results.get(block.id)));
					} else if (block?.type === 'image') {
						node.append(element('div', { class: 'label' }, '[image]'));
					}
				}
			} else if (typeof rich?.content === 'string') {
				node.append(markdownBlock(rich.content));
			} else if (message.text) {
				node.append(markdownBlock(message.text));
			}
			if (rich?.stopReason === 'error') {
				node.append(element('div', { class: 'failure' }, rich.errorMessage || 'The model provider failed.'));
			}
			break;
		}
		case 'toolResult':
			// A result whose call is shown is part of the call's line.
			if (rich?.toolCallId && calls.has(rich.toolCallId)) {
				node.hidden = true;
			} else {
				node.append(buildTool(chat, { id: rich?.toolCallId ?? message.id, name: rich?.toolName ?? 'Tool result' }, message));
			}
			break;
		case 'custom':
			if (rich?.display === true) {
				node.append(element('div', { class: 'label' }, 'Notice'), markdownBlock(readContentText(rich.content) || message.text));
			} else {
				node.hidden = true;
			}
			break;
		case 'command':
			node.append(element('div', { class: 'label' }, rich?.command ?? 'Command'), markdownBlock(message.text));
			break;
		default:
			if (message.text) {
				node.append(element('div', { class: 'label' }, message.role), markdownBlock(message.text));
			} else {
				node.hidden = true;
			}
			break;
	}
	return node;
}

// Opens or closes a part of the transcript the reader tapped; what is open lives on the chat, since lines are built again as they change.
function flipOpen(chat, key, node) {
	if (!chat.open.delete(key)) {
		chat.open.add(key);
	}
	node.replaceWith(node.rebuild());
}

function buildThinking(chat, key, text) {
	const open = chat.open.has(key);
	const node = element('div', { class: 'thinking' + (open ? ' open' : '') },
		element('button', { type: 'button', class: 'step thought', 'aria-expanded': String(open), onclick: () => flipOpen(chat, key, node) },
			element('span', { class: 'verb' }, 'Thinking'),
			element('span', { class: 'chevron', html: icons.chevron })),
		open ? element('div', { class: 'thought-body' }, markdownBlock(text)) : null);
	node.rebuild = () => buildThinking(chat, key, text);
	return node;
}

// ---------- Tools, drawn as Tern draws them ----------

const PREVIEW_LINES = 12;
const BASH_TAIL = 6;

const stripAnsi = text => String(text).replace(/\x1b\[[0-9;?]*[ -/]*[@-~]/g, '').replace(/\x1b\][^\x07]*\x07/g, '');

function summarizeArguments(args) {
	if (!args || typeof args !== 'object') {
		return '';
	}
	for (const name of ['command', 'path', 'file_path', 'pattern', 'query', 'url', 'description', 'prompt']) {
		if (typeof args[name] === 'string' && args[name].trim()) {
			return args[name].trim().split('\n')[0];
		}
	}
	const first = Object.values(args).find(value => typeof value === 'string' && value.trim());
	return first ? first.trim().split('\n')[0] : '';
}

function readToolStatus(chat, callId, result) {
	if (result) {
		return result.richContent?.isError ? 'failed' : 'done';
	}
	const live = chat.tools.get(callId);
	if (live) {
		return live.type === 'tool_execution_end' ? (live.isError ? 'failed' : 'done') : 'running';
	}
	return chat.session?.isBusy ? 'requested' : '';
}

// A finished tool's result message, else the live tool's payload, as { content, details, isError }.
function readToolResult(chat, callId, result) {
	if (result) {
		const rich = result.richContent ?? {};
		return { content: rich.content ?? result.text ?? '', details: rich.details, isError: Boolean(rich.isError) };
	}
	const live = chat.tools.get(callId);
	const payload = live?.result ?? live?.partialResult ?? live?.update;
	if (!payload) {
		return null;
	}
	return { content: payload.content ?? payload, details: payload.details, isError: Boolean(live.isError) };
}

function readResultText(found) {
	if (!found) {
		return '';
	}
	const content = found.content;
	const text = readContentText(content) || (content && typeof content === 'object' && !Array.isArray(content) ? JSON.stringify(content, null, 2) : '');
	return stripAnsi(text);
}

// The file a tool works on, with any line selector; a hashline edit names it in its input's header.
function readToolPath(args) {
	for (const name of ['path', 'file_path', 'filePath']) {
		if (typeof args[name] === 'string' && args[name] && !args[name].includes('\n')) {
			return args[name];
		}
	}
	return /^\[(.+?)#[0-9A-Fa-f]{4}\]/m.exec(typeof args.input === 'string' ? args.input : '')?.[1] ?? '';
}

// A path inside the chat's project shows relative to it.
function shortenPath(path) {
	const shown = String(path ?? '').replace(/\\/g, '/');
	const info = state.chat ? state.conversations.get(state.chat.id) : null;
	const root = String(findProject(info?.projectId)?.directory ?? '').replace(/\\/g, '/').replace(/\/+$/, '');
	return root && shown.toLowerCase().startsWith(root.toLowerCase() + '/') ? shown.slice(root.length + 1) : shown;
}

// A path as its folder, muted, then its file name and any line selector.
function buildPath(path) {
	const shown = shortenPath(path);
	const slash = shown.lastIndexOf('/') + 1;
	const file = shown.slice(slash);
	const colon = file.indexOf(':', 1);
	const [name, selector] = colon > 0 ? [file.slice(0, colon), file.slice(colon)] : [file, ''];
	return element('span', { class: 'path' },
		slash > 0 ? element('span', { class: 'dir' }, shown.slice(0, slash)) : null,
		element('span', { class: 'file' }, name),
		selector ? element('span', { class: 'sel' }, selector) : null);
}

const toolVerbs = { web_search: 'Search', todo_write: 'Todo', ast_edit: 'Edit', ast_grep: 'Grep' };

function toolVerb(name) {
	const verb = toolVerbs[name] ?? name.replace(/_/g, ' ');
	return verb.charAt(0).toUpperCase() + verb.slice(1);
}

function buildMark(status) {
	switch (status) {
		case 'running':
			return element('span', { class: 'spinner', role: 'img', 'aria-label': 'Running' });
		case 'failed':
			return element('span', { class: 'mark failed', role: 'img', 'aria-label': 'Failed' }, '✗');
		case 'done':
			return element('span', { class: 'mark done', role: 'img', 'aria-label': 'Done' }, '✓');
		case 'requested':
			return element('span', { class: 'mark waiting', role: 'img', 'aria-label': 'Waiting' }, '•');
		default:
			return null;
	}
}

function buildCounts(added, removed) {
	return [
		added > 0 ? element('span', { class: 'count add' }, '+' + added) : null,
		removed > 0 ? element('span', { class: 'count del' }, '−' + removed) : null,
	];
}

// One tool line: its verb in bold, what it worked on, any counts, and its status mark at the end.
function buildStep(verb, target, status, open, toggle, ...extra) {
	return element('button', { type: 'button', class: 'step' + (open ? ' open' : ''), 'aria-expanded': String(open), onclick: toggle },
		element('span', { class: 'verb' }, verb),
		element('span', { class: 'target' }, target),
		...extra,
		buildMark(status));
}

// Code or output that shows its first lines until the reader asks for the rest.
function buildCode(text, className = '') {
	const lines = stripAnsi(text).replace(/\r\n?/g, '\n').replace(/\n+$/, '').split('\n');
	const pre = element('pre', { class: 'code' });
	const card = element('div', { class: 'code-card ' + className }, pre);
	const folds = lines.length > PREVIEW_LINES + 3;
	const show = all => pre.textContent = (all || !folds ? lines : lines.slice(0, PREVIEW_LINES)).join('\n');
	show(false);
	if (folds) {
		const more = element('button', { type: 'button', class: 'more' }, `Show ${plural(lines.length - PREVIEW_LINES, 'more line', 'more lines')}`);
		more.addEventListener('click', () => {
			const all = more.classList.toggle('on');
			show(all);
			more.textContent = all ? 'Show less' : `Show ${plural(lines.length - PREVIEW_LINES, 'more line', 'more lines')}`;
		});
		card.append(more);
	}
	return card;
}

// Omp's numbered diff, whose rows read " 42|text", "-42|text" or "+42|text"; a jump in either side's numbers marks skipped lines.
function parseDiff(diff) {
	const rows = [];
	let lastOld = null;
	let lastNew = null;
	let offset = 0;
	const gap = (last, number) => {
		if (last !== null && number !== last + 1) {
			rows.push({ kind: 'gap', number: Math.max(0, number - last - 1), code: '' });
		}
	};
	for (const raw of String(diff ?? '').replace(/\r\n?/g, '\n').split('\n')) {
		const match = /^([ +-])\s*(\d+)\|(.*)$/.exec(raw);
		if (!match) {
			continue;
		}
		const number = Number(match[2]);
		if (match[1] === '+') {
			gap(lastNew, number);
			rows.push({ kind: 'add', number, code: match[3] });
			lastNew = number;
			offset++;
			continue;
		}
		gap(lastOld, number);
		lastOld = number;
		if (match[1] === '-') {
			rows.push({ kind: 'del', number, code: match[3] });
			offset--;
		} else {
			rows.push({ kind: 'ctx', number: number + offset, code: match[3] });
			lastNew = number + offset;
		}
	}
	return rows;
}

// The files a tool changed: an edit's reported diffs, or a written file's content as added lines.
function readDiffs(name, args, found) {
	if (found?.isError) {
		return [];
	}
	if (name === 'write') {
		const path = readToolPath(args);
		if (!path || typeof args.content !== 'string') {
			return [];
		}
		const lines = args.content.replace(/\r\n?/g, '\n').replace(/\n$/, '').split('\n');
		return [{ path, rows: lines.map((code, index) => ({ kind: 'add', number: index + 1, code })) }];
	}
	const details = found?.details;
	if (!details || typeof details !== 'object') {
		return [];
	}
	const items = Array.isArray(details.perFileResults) ? details.perFileResults : [details];
	return items
		.map(item => ({ path: item?.path || readToolPath(args) || 'file', rows: parseDiff(item?.diff) }))
		.filter(file => file.rows.length > 0);
}

function buildDiff(rows) {
	const inner = element('div', { class: 'diff-inner' });
	const card = element('div', { class: 'code-card diff' }, element('div', { class: 'diff-scroll' }, inner));
	const folds = rows.length > PREVIEW_LINES + 3;
	const show = all => inner.replaceChildren(...(all || !folds ? rows : rows.slice(0, PREVIEW_LINES)).map(row => row.kind === 'gap'
		? element('div', { class: 'row gap' }, `⋯ ${plural(row.number, 'line', 'lines')}`)
		: element('div', { class: 'row ' + row.kind },
			element('span', { class: 'ln' }, String(row.number)),
			element('span', { class: 'sign' }, row.kind === 'add' ? '+' : row.kind === 'del' ? '−' : ' '),
			element('span', { class: 'src' }, row.code))));
	show(false);
	if (folds) {
		const more = element('button', { type: 'button', class: 'more' }, `Show ${plural(rows.length - PREVIEW_LINES, 'more line', 'more lines')}`);
		more.addEventListener('click', () => {
			const all = more.classList.toggle('on');
			show(all);
			more.textContent = all ? 'Show less' : `Show ${plural(rows.length - PREVIEW_LINES, 'more line', 'more lines')}`;
		});
		card.append(more);
	}
	return card;
}

function buildTool(chat, call, result) {
	const callId = call.id ?? '';
	const name = String(call.name ?? 'tool');
	const args = call.arguments && typeof call.arguments === 'object' ? call.arguments : {};
	const status = readToolStatus(chat, callId, result);
	const found = readToolResult(chat, callId, result);
	const intent = typeof chat.intents?.[callId] === 'string' && chat.intents[callId] ? chat.intents[callId] : typeof args.i === 'string' ? args.i : '';
	const diffs = name === 'bash' ? [] : readDiffs(name, args, found);
	const node = name === 'bash' ? buildBash(chat, callId, args, status, found, intent)
		: diffs.length > 0 ? buildEdit(chat, callId, name, status, diffs)
			: buildGeneric(chat, callId, name, args, status, found, intent);
	node.dataset.call = callId;
	node.rebuild = () => buildTool(chat, call, collectResults(chat.messages).get(callId) ?? result);
	return node;
}

// A shell command as a terminal card: the command, the end of its output, and how it ended.
function buildBash(chat, callId, args, status, found, intent) {
	const open = chat.open.has(callId);
	const lines = readResultText(found).replace(/\n+$/, '').split('\n').filter((line, index, all) => all.length > 1 || line);
	const shown = open ? lines : lines.slice(-BASH_TAIL);
	const exit = found?.details?.exitCode;
	const outcome = status === 'running' ? 'Running' : status === 'requested' ? 'Waiting'
		: typeof exit === 'number' ? `Exit ${exit}` : status === 'failed' ? 'Failed' : 'Done';
	const node = element('div', { class: 'tool bash ' + status });
	node.append(element('div', {
		class: 'term', role: 'button', tabindex: '0', 'aria-expanded': String(open),
		onclick: () => flipOpen(chat, callId, node),
		onkeydown: event => {
			if (event.key === 'Enter' || event.key === ' ') {
				event.preventDefault();
				flipOpen(chat, callId, node);
			}
		},
	},
	intent ? element('div', { class: 'term-intent' }, intent) : null,
	element('div', { class: 'cmd' }, element('span', { class: 'prompt' }, '$ '), String(args.command ?? '')),
	shown.length > 0 ? element('pre', { class: 'out' }, (lines.length > shown.length ? '…\n' : '') + shown.join('\n')) : null,
	element('div', { class: 'foot' }, element('span', {}, outcome), buildMark(status))));
	return node;
}

// A file change: the step names the file with its counts, and the diff shows at once; tapping the step folds it away.
function buildEdit(chat, callId, name, status, diffs) {
	const key = 'fold:' + callId;
	const folded = chat.open.has(key);
	const added = diffs.reduce((sum, file) => sum + file.rows.filter(row => row.kind === 'add').length, 0);
	const removed = diffs.reduce((sum, file) => sum + file.rows.filter(row => row.kind === 'del').length, 0);
	const node = element('div', { class: 'tool edit' });
	node.append(buildStep(toolVerb(name), diffs.length === 1 ? buildPath(diffs[0].path) : plural(diffs.length, 'file', 'files'), status, !folded,
		() => flipOpen(chat, key, node), ...buildCounts(added, removed)));
	if (!folded) {
		for (const file of diffs) {
			if (diffs.length > 1) {
				node.append(element('div', { class: 'diff-title' }, buildPath(file.path),
					...buildCounts(file.rows.filter(row => row.kind === 'add').length, file.rows.filter(row => row.kind === 'del').length)));
			}
			node.append(buildDiff(file.rows));
		}
	}
	return node;
}

function buildGeneric(chat, callId, name, args, status, found, intent) {
	const open = chat.open.has(callId);
	const path = readToolPath(args);
	let target;
	if (name === 'grep' || name === 'ast_grep') {
		target = element('span', {}, element('span', { class: 'quote' }, `"${args.pattern ?? ''}"`), path ? element('span', { class: 'dir' }, ' in ' + shortenPath(path)) : null);
	} else if (name === 'web_search') {
		target = String(args.query ?? intent);
	} else if (path) {
		target = buildPath(path);
	} else {
		target = intent || summarizeArguments(args);
	}
	const node = element('div', { class: 'tool' });
	node.append(buildStep(toolVerb(name), target, status, open, () => flipOpen(chat, callId, node),
		name === 'eval' && typeof args.language === 'string' ? element('span', { class: 'badge' }, args.language) : null));
	if (open) {
		node.append(buildToolDetails(name, args, found));
	}
	return node;
}

function buildToolDetails(name, args, found) {
	const parts = [];
	const code = name === 'eval' ? args.code : '';
	if (typeof code === 'string' && code) {
		parts.push(buildCode(code));
	} else if (name !== 'read' && name !== 'web_search') {
		const shown = Object.fromEntries(Object.entries(args).filter(([key]) => key !== 'i'));
		if (Object.keys(shown).length > 0) {
			parts.push(buildCode(JSON.stringify(shown, null, 2), 'quiet'));
		}
	}
	const output = readResultText(found);
	if (output) {
		parts.push(name === 'web_search' ? element('div', { class: 'answer' }, markdownBlock(output)) : buildCode(output));
	}
	return element('div', { class: 'tool-body' }, parts.length > 0 ? parts : element('div', { class: 'label' }, 'No output yet.'));
}

// Several reads in a row: "Read 3 files" over one chip per file; a chip shows that read's output.
function buildReads(chat, calls, results) {
	const node = element('div', { class: 'tool reads' });
	const statuses = calls.map(call => readToolStatus(chat, call.id, results.get(call.id)));
	const status = statuses.includes('running') ? 'running' : statuses.includes('failed') ? 'failed'
		: statuses.every(item => item === 'done') ? 'done' : statuses.includes('requested') ? 'requested' : '';
	node.append(
		element('div', { class: 'step static' }, element('span', { class: 'verb' }, 'Read'), element('span', { class: 'target' }, plural(calls.length, 'file', 'files')), buildMark(status)),
		element('div', { class: 'chips' }, calls.map((call, index) => element('button', {
			type: 'button', class: 'chip ' + statuses[index] + (chat.open.has(call.id) ? ' open' : ''), 'aria-expanded': String(chat.open.has(call.id)),
			onclick: () => flipOpen(chat, call.id, node),
		}, buildPath(readToolPath(call.arguments ?? {}) || 'file')))));
	for (const call of calls.filter(item => chat.open.has(item.id))) {
		const output = readResultText(readToolResult(chat, call.id, results.get(call.id)));
		if (output) {
			node.append(buildCode(output));
		}
	}
	node.dataset.call = calls.map(call => call.id).join(' ');
	node.rebuild = () => {
		const fresh = collectResults(chat.messages);
		return buildReads(chat, calls, new Map(calls.map(call => [call.id, fresh.get(call.id) ?? results.get(call.id)])));
	};
	return node;
}

function refreshToolLine(chat, callId) {
	if (!isShowing(chat) || !callId) {
		return;
	}
	const old = $('transcript').querySelector(`[data-call~="${CSS.escape(callId)}"]`);
	if (old?.rebuild) {
		old.replaceWith(old.rebuild());
	}
}

function renderSession() {
	const chat = state.chat;
	if (!isShowing(chat)) {
		return;
	}
	const session = chat.session ?? {};
	renderHeader();
	const activity = $('activity');
	activity.hidden = !session.isBusy;
	if (session.isBusy) {
		activity.replaceChildren(element('span', { class: 'spinner small' }), element('span', {}, session.status || 'Working'));
	}
	// The context the chat uses, as a line along the composer's top edge.
	const share = session.contextWindow > 0 && typeof session.contextTokens === 'number' ? Math.min(1, session.contextTokens / session.contextWindow) : 0;
	const meter = $('meter');
	meter.style.width = (share * 100).toFixed(1) + '%';
	meter.classList.toggle('high', share > 0.85);
	meter.title = share > 0 ? Math.round(share * 100) + '% of the context used' : '';
	const queued = [
		...(session.queuedSteering ?? []).map(text => element('div', { class: 'queued' }, element('span', { class: 'queued-kind' }, 'Steer'), text)),
		...(session.queuedFollowUps ?? []).map(text => element('div', { class: 'queued' }, element('span', { class: 'queued-kind' }, 'Next'), text)),
	];
	$('queue').replaceChildren(...queued);
	$('queue').hidden = queued.length === 0;
	renderDialog(chat);
	renderComposer();
}

// ---------- Dialogs ----------

function answerDialog(chat, id, response) {
	callChat(chat, 'AnswerDialog', [id, { type: 'extension_ui_response', id, ...response }]).catch(reportFailure);
}

function renderDialog(chat) {
	const dialogs = chat.session?.dialogs ?? [];
	const dialog = dialogs[0];
	const key = dialog ? JSON.stringify([dialog.id, chat.session?.selections ?? {}, canControl() && state.connected]) : '';
	if (key === view.dialogKey) {
		return;
	}
	const slot = $('dialog');
	const entering = !view.dialogKey && Boolean(dialog);
	view.dialogKey = key;
	if (!dialog) {
		slot.replaceChildren();
		return;
	}
	const card = buildDialog(chat, dialog);
	slot.replaceChildren(card);
	// A new question rises in as a sheet does; one that only changed its picks stays put.
	if (entering && canAnimate()) {
		card.animate([{ transform: 'translateY(24px)', opacity: 0 }, { transform: 'none', opacity: 1 }], { duration: 320, easing: SLIDE_EASING });
	}
}

function buildDialog(chat, dialog) {
	const id = String(dialog.id ?? '');
	const method = dialog.method;
	const disabled = !(canControl() && state.connected);
	const card = element('div', { class: 'dialog', role: 'group', 'aria-label': 'Tool question' },
		element('div', { class: 'dialog-title' }, element('span', { class: 'status waiting' }), markdownBlock(dialog.title || 'Your input is needed')),
		dialog.message ? markdownBlock(dialog.message) : null);
	const actions = element('div', { class: 'actions' });
	const textOf = (inputKey, initial) => {
		if (!chat.inputs.has(inputKey)) {
			chat.inputs.set(inputKey, initial ?? '');
		}
		return chat.inputs.get(inputKey);
	};

	if (method === 'open_url') {
		const url = dialog.launchUrl || dialog.url || '';
		if (isSafeUrl(url)) {
			card.append(element('a', { href: url, target: '_blank', rel: 'noopener noreferrer' }, 'Open authorization page'));
		}
		if (dialog.instructions) {
			card.append(element('div', { class: 'hint' }, dialog.instructions));
		}
	} else if (method === 'select' && Array.isArray(dialog.options)) {
		const details = Array.isArray(dialog.optionDetails) ? dialog.optionDetails : [];
		dialog.options.forEach((option, index) => {
			const value = String(option ?? '');
			const description = details[index]?.description;
			card.append(element('button', { type: 'button', class: 'option', disabled, onclick: () => answerDialog(chat, id, { value }) },
				element('span', {}, value), description ? element('span', { class: 'description' }, description) : null));
		});
	} else if (method === 'confirm') {
		actions.append(
			element('button', { type: 'button', disabled, onclick: () => answerDialog(chat, id, { confirmed: false }) }, 'Decline'),
			element('button', { type: 'button', class: 'primary', disabled, onclick: () => answerDialog(chat, id, { confirmed: true }) }, 'Confirm'));
	} else if (method === 'ask' && Array.isArray(dialog.questions)) {
		const selections = chat.session?.selections ?? {};
		for (const question of dialog.questions) {
			const questionKey = id + '.' + question.id;
			const multi = question.multi === true || question.multi === 'true';
			const picked = new Set(selections[questionKey] ?? []);
			const custom = element('textarea', { rows: '2', disabled, 'aria-label': 'Custom answer' });
			custom.value = textOf(questionKey, '');
			custom.addEventListener('input', () => chat.inputs.set(questionKey, custom.value));
			card.append(element('div', { class: 'question' },
				markdownBlock(question.question ?? ''),
				(question.options ?? []).map(option => element('button', {
					type: 'button', class: 'option' + (picked.has(option.label) ? ' on' : ''), disabled, 'aria-pressed': String(picked.has(option.label)),
					onclick: () => callChat(chat, 'UpdateSelection', [questionKey, option.label, multi]).catch(reportFailure),
				}, element('span', {}, option.label), option.description ? element('span', { class: 'description' }, option.description) : null)),
				element('div', { class: 'hint' }, multi ? 'Or add your own answer' : 'Or write your own answer'),
				custom));
		}
		actions.append(element('button', {
			type: 'button', class: 'primary', disabled,
			onclick: () => {
				const answers = dialog.questions.map(question => {
					const questionKey = id + '.' + question.id;
					const customInput = (chat.inputs.get(questionKey) ?? '').trim();
					const multi = question.multi === true || question.multi === 'true';
					return { id: question.id, selectedOptions: !multi && customInput ? [] : [...(selections[questionKey] ?? [])], customInput };
				});
				answerDialog(chat, id, { answers });
			},
		}, 'Submit answers'));
	} else if (method === 'input' || method === 'editor') {
		const secret = dialog.secret === true || dialog.secret === 'true';
		const field = method === 'input'
			? element('input', { type: secret ? 'password' : 'text', placeholder: dialog.placeholder || null, disabled, 'aria-label': 'Tool answer' })
			: element('textarea', { rows: '5', disabled, 'aria-label': 'Tool answer' });
		field.value = textOf(id, dialog.prefill ?? dialog.value ?? '');
		field.addEventListener('input', () => chat.inputs.set(id, field.value));
		const submit = () => answerDialog(chat, id, { value: field.value });
		if (method === 'input') {
			field.addEventListener('keydown', event => {
				if (event.key === 'Enter') {
					event.preventDefault();
					submit();
				}
			});
		}
		card.append(field);
		actions.append(element('button', { type: 'button', class: 'primary', disabled, onclick: submit }, 'Submit answer'));
	} else if (method === 'form' && typeof dialog.html === 'string') {
		buildHtmlForm(chat, id, dialog.html, card, actions, disabled);
	}

	actions.prepend(method === 'open_url'
		? element('button', { type: 'button', class: 'quiet', disabled, onclick: () => callChat(chat, 'DismissDialog', [id]).catch(reportFailure) }, 'Dismiss')
		: element('button', { type: 'button', class: 'quiet', disabled, onclick: () => answerDialog(chat, id, { cancelled: true }) }, 'Cancel'));
	card.append(actions);
	return card;
}

// ---------- HTML form dialogs ----------

// Omp's ask tool sends its questions as an HTML form. Only these elements and attributes reach the page:
// elements Omp ignores and embedded content are dropped with their content, any other element is unwrapped.
const formTags = new Set([
	'p', 'div', 'span', 'br', 'hr', 'b', 'strong', 'i', 'em', 'code', 'kbd', 'samp', 'tt', 'pre', 'ul', 'ol', 'li',
	'table', 'thead', 'tbody', 'tfoot', 'tr', 'th', 'td', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'fieldset', 'legend', 'label',
	'blockquote', 'section', 'details', 'summary', 'figure', 'figcaption', 'dl', 'dt', 'dd',
	'input', 'select', 'option', 'optgroup', 'textarea',
]);
const formDroppedTags = new Set([
	'applet', 'audio', 'button', 'canvas', 'embed', 'frame', 'frameset', 'head', 'iframe', 'link', 'meta', 'noembed',
	'noframes', 'noscript', 'object', 'script', 'style', 'template', 'title', 'video',
]);
const formAttributes = new Set([
	'name', 'value', 'type', 'checked', 'selected', 'disabled', 'required', 'multiple', 'min', 'max', 'step', 'pattern',
	'minlength', 'maxlength', 'placeholder', 'rows', 'for', 'id', 'alt', 'title', 'aria-label', 'colspan', 'rowspan',
]);
const formDroppedInputTypes = new Set(['button', 'file', 'image', 'reset', 'submit']);
const isSafeImageSource = src => /^(https?:|data:image\/)/i.test(src);
const normalizeText = text => text.replace(/\s+/g, ' ').trim();

// Copies the children of a parsed node into this document through the allow lists. Ids and label targets get the
// dialog's prefix so they cannot reach the page's own elements.
function sanitizeFormNodes(source, prefix) {
	const copies = [];
	for (const node of source.childNodes) {
		if (node.nodeType === Node.TEXT_NODE) {
			copies.push(document.createTextNode(node.data));
			continue;
		}
		if (node.nodeType !== Node.ELEMENT_NODE) {
			continue;
		}
		const tag = node.localName.toLowerCase();
		if (tag === 'svg') {
			// An SVG drawn as an image runs no script and loads nothing.
			const markup = new XMLSerializer().serializeToString(node);
			const alt = normalizeText(node.querySelector('title')?.textContent ?? '') || node.getAttribute('aria-label');
			copies.push(element('img', { src: 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(markup), alt }));
		} else if (tag === 'img') {
			const src = (node.getAttribute('src') ?? '').trim();
			const alt = node.getAttribute('alt');
			if (isSafeImageSource(src)) {
				copies.push(element('img', { src, alt, title: node.getAttribute('title') }));
			} else if (alt) {
				copies.push(element('span', { class: 'hint' }, alt));
			}
		} else if (formTags.has(tag)) {
			if (tag === 'input' && formDroppedInputTypes.has((node.getAttribute('type') ?? '').trim().toLowerCase())) {
				continue;
			}
			const copy = document.createElement(tag);
			for (const attribute of node.attributes) {
				if (formAttributes.has(attribute.name)) {
					copy.setAttribute(attribute.name, attribute.name === 'id' || attribute.name === 'for' ? prefix + attribute.value : attribute.value);
				}
			}
			copy.append(...sanitizeFormNodes(node, prefix));
			copies.push(copy);
		} else if (!formDroppedTags.has(tag)) {
			copies.push(...sanitizeFormNodes(node, prefix));
		}
	}
	return copies;
}

// The label that wraps a control, else the control itself: what the form places things after.
function formAnchor(control, root) {
	const label = control.closest('label');
	return label && root.contains(label) ? label : control;
}

// A node's text without the text of the controls inside it.
function formTextOutsideControls(node) {
	const copy = node.cloneNode(true);
	copy.querySelectorAll('input, select, textarea').forEach(control => control.remove());
	return normalizeText(copy.textContent);
}

// A control's label: its <label>, else in a table its cell's text or column header, else aria-label or title.
function formLabelText(control, root) {
	const label = control.closest('label') ?? (control.id ? [...root.querySelectorAll('label[for]')].find(node => node.getAttribute('for') === control.id) : null);
	const labelText = label && root.contains(label) ? formTextOutsideControls(label) : '';
	if (labelText) {
		return labelText;
	}
	const cell = control.closest('td, th');
	if (cell && root.contains(cell)) {
		const cellText = formTextOutsideControls(cell);
		if (cellText) {
			return cellText;
		}
		const header = [...cell.closest('table')?.querySelectorAll('tr') ?? []].find(row => row.cells.length > 0 && [...row.cells].every(node => node.localName === 'th'));
		const headerText = header ? normalizeText(header.cells[cell.cellIndex]?.textContent ?? '') : '';
		if (headerText) {
			return headerText;
		}
	}
	return control.getAttribute('aria-label') || control.getAttribute('title') || '';
}

const formNumberAttribute = (control, name) => {
	const raw = control.getAttribute(name);
	const number = raw === null || !raw.trim() ? NaN : Number(raw);
	return Number.isFinite(number) ? number : undefined;
};

// Reads the fields the way Omp does: hidden values, one choice field per radio or checkbox name (at its first
// option), one per select, and one text field per other control. Controls without a name carry no answer.
function readHtmlForm(root) {
	const hidden = [];
	const fields = [];
	const groups = new Map();
	for (const control of root.querySelectorAll('input, select, textarea')) {
		const name = control.getAttribute('name');
		const tag = control.localName;
		const type = tag === 'input' ? (control.getAttribute('type') ?? '').trim().toLowerCase() || 'text' : tag;
		if (type === 'hidden') {
			if (name) {
				hidden.push([name, control.getAttribute('value') ?? '']);
			}
			continue;
		}
		if (!name) {
			control.disabled = true;
			continue;
		}
		if (type === 'radio' || type === 'checkbox') {
			const groupKey = type + '\n' + name;
			let field = groups.get(groupKey);
			if (!field) {
				field = { kind: 'choice', name, multi: type === 'checkbox', select: false, required: false, options: [] };
				groups.set(groupKey, field);
				fields.push(field);
			}
			const value = control.getAttribute('value');
			field.options.push({
				control, value: value ?? 'on', label: formLabelText(control, root) || value || name,
				checked: control.hasAttribute('checked'), disabled: control.hasAttribute('disabled'),
			});
			field.required ||= control.hasAttribute('required');
		} else if (type === 'select') {
			const multi = control.hasAttribute('multiple');
			const options = [...control.querySelectorAll('option')].map(node => {
				const label = normalizeText(node.textContent);
				return { node, value: node.getAttribute('value') ?? label, label, checked: node.hasAttribute('selected'), disabled: node.hasAttribute('disabled') };
			});
			if (!multi) {
				const chosen = options.findIndex(option => option.checked);
				const index = chosen >= 0 ? chosen : options.findIndex(option => !option.disabled);
				options.forEach((option, optionIndex) => option.checked = optionIndex === index);
			}
			fields.push({ kind: 'choice', name, multi, select: true, required: control.hasAttribute('required'), control, options });
		} else {
			if (type === 'textarea' && !control.hasAttribute('rows')) {
				control.rows = 4;
			}
			fields.push({
				kind: 'text', name, type, control, required: control.hasAttribute('required'),
				value: type === 'textarea' ? control.textContent : control.getAttribute('value') ?? '',
				label: formLabelText(control, root),
				min: formNumberAttribute(control, 'min'), max: formNumberAttribute(control, 'max'),
				minLength: formNumberAttribute(control, 'minlength'), maxLength: formNumberAttribute(control, 'maxlength'),
				pattern: control.getAttribute('pattern') ?? undefined,
			});
		}
	}
	for (const field of fields) {
		field.other = field.kind === 'choice' && !field.select && field.options.length >= 2
			&& !field.options.some(option => /^\s*other\b/i.test(option.label));
	}
	return { hidden, fields };
}

function formTextValue(field, text) {
	if (field.type === 'number' || field.type === 'range') {
		const trimmed = text.trim();
		const number = Number(trimmed);
		if (trimmed && Number.isFinite(number)) {
			return number;
		}
	}
	return text;
}

// Omp's own checks and messages, so an answer it would refuse is never sent.
function validateFormField(field, value, text) {
	if (field.kind === 'choice') {
		const empty = value === undefined || (Array.isArray(value) && value.length === 0);
		return field.required && empty ? (field.multi && field.options.length > 1 ? 'Select at least one' : 'Required') : '';
	}
	const trimmed = text.trim();
	if (!trimmed) {
		return field.required ? 'Required' : '';
	}
	if (field.type === 'number' || field.type === 'range') {
		const number = Number(trimmed);
		if (!Number.isFinite(number)) {
			return 'Enter a number';
		}
		if (field.min !== undefined && number < field.min) {
			return `Must be at least ${field.min}`;
		}
		if (field.max !== undefined && number > field.max) {
			return `Must be at most ${field.max}`;
		}
	}
	if (field.minLength !== undefined && text.length < field.minLength) {
		return `Needs at least ${field.minLength} characters`;
	}
	if (field.maxLength !== undefined && text.length > field.maxLength) {
		return `At most ${field.maxLength} characters`;
	}
	if (field.type === 'email' && !/^[^\s@]+@[^\s@]+$/.test(trimmed)) {
		return 'Enter an email address';
	}
	if (field.type === 'url') {
		try {
			new URL(trimmed);
		} catch {
			return 'Enter a full URL';
		}
	}
	if (field.pattern !== undefined) {
		let pattern = null;
		try {
			pattern = new RegExp('^(?:' + field.pattern + ')$');
		} catch {
			// Omp ignores a pattern it cannot compile.
		}
		if (pattern && !pattern.test(text)) {
			return 'Must match ' + (field.pattern.length > 40 ? field.pattern.slice(0, 39) + '…' : field.pattern);
		}
	}
	return '';
}

// Removes nodes and the line breaks after them, then any container they leave empty.
function removeFormNodes(nodes, root) {
	const parents = new Set();
	for (const node of nodes) {
		let next = node.nextSibling;
		while (next?.nodeType === Node.TEXT_NODE && !next.data.trim()) {
			next = next.nextSibling;
		}
		if (next?.localName === 'br') {
			next.remove();
		}
		parents.add(node.parentNode);
		node.remove();
	}
	for (let parent of parents) {
		while (parent && parent !== root && root.contains(parent) && !parent.matches('td, th') && !parent.textContent.trim() && !parent.querySelector('input, select, textarea, img, .choices')) {
			const up = parent.parentNode;
			parent.remove();
			parent = up;
		}
	}
}

function buildHtmlForm(chat, id, html, card, actions, disabled) {
	const source = new DOMParser().parseFromString(html, 'text/html');
	const root = element('div', { class: 'markdown html-form' }, sanitizeFormNodes(source.querySelector('form') ?? source.body, 'form-' + id + '-'));
	const { hidden, fields } = readHtmlForm(root);
	const send = entries => answerDialog(chat, id, { data: Object.fromEntries([...hidden, ...entries]) });

	// Typed text and picked options live on the chat, because the card is rebuilt on every render.
	const names = new Map();
	for (const field of fields) {
		const count = (names.get(field.name) ?? 0) + 1;
		names.set(field.name, count);
		field.key = id + '.' + field.name + (count > 1 ? '#' + count : '');
		if (field.kind === 'text') {
			if (!chat.inputs.has(field.key)) {
				chat.inputs.set(field.key, field.value);
			}
			continue;
		}
		if (!chat.picks.has(field.key)) {
			chat.picks.set(field.key, field.options.flatMap((option, index) => option.checked ? [index] : []));
		}
		if (field.other && !chat.inputs.has(field.key + '.other')) {
			chat.inputs.set(field.key + '.other', '');
		}
	}
	const otherText = field => field.other ? (chat.inputs.get(field.key + '.other') ?? '').trim() : '';
	const valueOf = field => {
		if (field.kind === 'text') {
			return formTextValue(field, chat.inputs.get(field.key) ?? '');
		}
		const picked = (chat.picks.get(field.key) ?? [])
			.filter(index => field.options[index] && !field.options[index].disabled)
			.map(index => field.options[index].value);
		const other = otherText(field);
		if (field.multi && field.options.length > 1) {
			return other ? [...picked, other] : picked;
		}
		return other || picked[0];
	};
	const otherInput = (field, placeholder) => {
		const input = element('input', { type: 'text', class: 'other', placeholder, 'aria-label': 'Other answer', enterkeyhint: 'send', disabled });
		input.value = chat.inputs.get(field.key + '.other') ?? '';
		return input;
	};

	// One radio group and nothing else to fill: its options answer at once.
	const lone = fields.length === 1 && fields[0].kind === 'choice' && !fields[0].select && !fields[0].multi ? fields[0] : null;
	if (lone) {
		const row = element('div', { class: 'choices' }, lone.options.map(option => element('button', {
			type: 'button', class: 'option' + (option.checked ? ' on' : ''), disabled: disabled || option.disabled, 'aria-pressed': String(option.checked),
			onclick: () => send([[lone.name, option.value]]),
		}, element('span', {}, option.label))));
		// Buttons go where the first option was, or before the outermost table that held it.
		const first = formAnchor(lone.options[0].control, root);
		let table = first.closest('table');
		while (table?.parentElement?.closest('table')) {
			table = table.parentElement.closest('table');
		}
		(table ?? first).before(row);
		const labels = [...root.querySelectorAll('label[for]')];
		removeFormNodes(new Set(lone.options.flatMap(option => [
			formAnchor(option.control, root),
			...labels.filter(label => option.control.id && label.getAttribute('for') === option.control.id),
		])), root);
		if (lone.other) {
			const other = otherInput(lone, 'Or write your own answer');
			other.addEventListener('input', () => chat.inputs.set(lone.key + '.other', other.value));
			other.addEventListener('keydown', event => {
				if (event.key === 'Enter' && !event.isComposing) {
					event.preventDefault();
					const text = other.value.trim();
					if (text) {
						send([[lone.name, text]]);
					}
				}
			});
			row.after(other);
		}
		card.append(root);
		return;
	}

	const errors = new Map();
	const check = field => {
		const message = validateFormField(field, valueOf(field), chat.inputs.get(field.key) ?? '');
		const node = errors.get(field);
		node.textContent = message;
		node.hidden = !message;
		return message;
	};
	const submit = () => {
		const invalid = fields.filter(field => check(field));
		if (invalid.length > 0) {
			(invalid[0].control ?? invalid[0].options[0].control).focus();
			return;
		}
		send(fields.flatMap(field => {
			const value = valueOf(field);
			return value === undefined ? [] : [[field.name, value]];
		}));
	};
	const submitOnEnter = input => input.addEventListener('keydown', event => {
		if (event.key === 'Enter' && !event.isComposing) {
			event.preventDefault();
			submit();
		}
	});

	for (const field of fields) {
		const error = element('div', { class: 'hint error', role: 'alert', hidden: true });
		errors.set(field, error);
		const recheck = () => {
			if (!error.hidden) {
				check(field);
			}
		};
		if (field.kind === 'text') {
			const control = field.control;
			control.value = chat.inputs.get(field.key);
			control.addEventListener('input', () => {
				chat.inputs.set(field.key, control.value);
				recheck();
			});
			if (control.localName === 'input') {
				submitOnEnter(control);
			}
			const anchor = formAnchor(control, root);
			if (!field.label) {
				anchor.before(element('div', { class: 'hint' }, field.name.replace(/[_-]+/g, ' ')));
			}
			anchor.after(error);
			continue;
		}
		if (field.select) {
			const sync = () => field.options.forEach((option, index) => option.node.selected = chat.picks.get(field.key).includes(index));
			field.control.addEventListener('change', () => {
				chat.picks.set(field.key, field.options.flatMap((option, index) => option.node.selected ? [index] : []));
				recheck();
			});
			sync();
			formAnchor(field.control, root).after(error);
			continue;
		}
		const other = field.other ? otherInput(field, 'Other') : null;
		const pills = field.options.map(option => {
			const label = option.control.closest('label');
			return label && root.contains(label) && label.querySelectorAll('input, select, textarea').length === 1 ? label : null;
		});
		const sync = () => field.options.forEach((option, index) => {
			option.control.checked = chat.picks.get(field.key).includes(index);
			pills[index]?.classList.toggle('on', option.control.checked);
		});
		field.options.forEach((option, index) => {
			pills[index]?.classList.add('choice');
			option.control.addEventListener('change', () => {
				if (field.multi) {
					chat.picks.set(field.key, field.options.flatMap((item, itemIndex) => item.control.checked ? [itemIndex] : []));
				} else {
					// A picked option replaces the Other text, which would otherwise win.
					chat.picks.set(field.key, [index]);
					if (other) {
						other.value = '';
						chat.inputs.set(field.key + '.other', '');
					}
				}
				sync();
				recheck();
			});
		});
		sync();
		let last = formAnchor(field.options.at(-1).control, root);
		if (other) {
			other.addEventListener('input', () => {
				chat.inputs.set(field.key + '.other', other.value);
				if (!field.multi && other.value.trim()) {
					chat.picks.set(field.key, []);
					sync();
				}
				recheck();
			});
			submitOnEnter(other);
			last.after(other);
			last = other;
		}
		last.after(error);
	}
	if (disabled) {
		root.querySelectorAll('input, select, textarea').forEach(control => control.disabled = true);
	}
	card.append(root);
	actions.append(element('button', { type: 'button', class: 'primary', disabled, onclick: submit }, 'Submit'));
}

// ---------- Composer ----------

const typesWithEnter = () => !window.matchMedia('(pointer: coarse)').matches;

const composerMode = () => state.scopes.length > 0 && !canControl() ? 'view' : 'edit';

function buildComposer(chat) {
	view.composerMode = composerMode();
	const slot = $('composer');
	if (view.composerMode === 'view') {
		view.parts = null;
		slot.replaceChildren(element('div', { class: 'view-only' }, 'View only. Allow control for this device in Loom\u2019s Remote access to send messages.'));
		return;
	}
	const input = element('textarea', { rows: '1', placeholder: 'Message', 'aria-label': 'Message', enterkeyhint: typesWithEnter() ? 'send' : 'enter' });
	input.value = chat.composer;
	const resize = () => {
		input.style.height = 'auto';
		input.style.height = input.scrollHeight + 'px';
	};
	input.addEventListener('input', () => {
		chat.composer = input.value;
		resize();
		renderComposer();
	});
	input.addEventListener('keydown', event => {
		if (event.key === 'Enter' && !event.shiftKey && !event.isComposing && typesWithEnter()) {
			event.preventDefault();
			submitComposer(chat);
		}
	});
	const steer = element('button', {
		type: 'button', class: 'steer', title: 'Steer the running turn instead of queueing after it',
		onclick: () => {
			state.steer = !state.steer;
			renderComposer();
		},
	}, 'Steer');
	const send = element('button', { type: 'button', class: 'round send', 'aria-label': 'Send', html: icons.send, onclick: () => submitComposer(chat) });
	const stop = element('button', { type: 'button', class: 'round stop', 'aria-label': 'Stop', html: icons.stop, onclick: () => callChat(chat, 'Stop').catch(reportFailure) });
	slot.replaceChildren(element('div', { class: 'composer' }, steer, element('div', { class: 'field' }, input, stop, send)));
	view.parts = { input, steer, send, stop, resize };
	requestAnimationFrame(resize);
}

// While the agent works, an empty composer offers Stop where Send was; typed text sends, queueing after the turn or steering it.
function renderComposer() {
	const parts = view.parts;
	if (!parts || !isShowing(state.chat)) {
		return;
	}
	const busy = Boolean(state.chat.session?.isBusy);
	const typed = parts.input.value.trim().length > 0;
	parts.steer.hidden = !busy;
	parts.steer.classList.toggle('on', state.steer);
	parts.steer.setAttribute('aria-pressed', String(state.steer));
	parts.stop.hidden = !busy || typed;
	parts.send.hidden = busy && !typed;
	parts.send.disabled = !state.connected || !typed;
	parts.send.setAttribute('aria-label', busy ? (state.steer ? 'Steer' : 'Queue') : 'Send');
}

function restoreComposer(chat, text) {
	if (!text) {
		return;
	}
	chat.composer = text;
	const parts = view.parts;
	if (parts && isShowing(chat)) {
		parts.input.value = text;
		parts.resize();
		renderComposer();
	}
}

async function submitComposer(chat) {
	const parts = view.parts;
	const text = parts?.input.value ?? '';
	if (!text.trim() || !state.rpc) {
		return;
	}
	const clear = () => {
		chat.composer = '';
		parts.input.value = '';
		parts.resize();
		renderComposer();
	};
	const busy = Boolean(chat.session?.isBusy);
	view.stuck = true;
	try {
		if (text.trim() === '/clear' && !busy) {
			clear();
			await callChat(chat, 'Clear');
		} else if (busy) {
			// While the agent works, the message queues for after the turn or steers it, as the Steer switch says.
			if (await callChat(chat, 'Interject', [text, [], state.steer]) !== false) {
				clear();
			} else {
				// The host's agent is still connecting; the message stays in the composer.
				showBanner('The agent is not ready for another message yet. Try again in a moment.', true);
			}
		} else {
			chat.lastSent = text;
			clear();
			await callChat(chat, 'Send', [text, []]);
		}
	} catch (error) {
		restoreComposer(chat, text);
		reportFailure(error);
	}
}

// ---------- Start ----------

function watchScrolling() {
	const home = $('home');
	const transcript = $('transcript');
	// The large title gives way to the small one in the bar once it scrolls under it.
	home.addEventListener('scroll', () => $('list-nav').classList.toggle('compact', home.scrollTop > 40), { passive: true });
	transcript.addEventListener('scroll', () => {
		view.stuck = isNearBottom(transcript);
		$('jump').classList.toggle('on', transcript.scrollHeight - transcript.scrollTop - transcript.clientHeight > 600);
	}, { passive: true });
	// A keyboard, a question or a longer composer shrinks the transcript; the newest message stays in view when it was.
	new ResizeObserver(() => {
		if (view.stuck) {
			scrollToEnd();
		}
	}).observe(transcript);
	$('jump').addEventListener('click', () => transcript.scrollTo({ top: transcript.scrollHeight, behavior: canAnimate() ? 'smooth' : 'auto' }));
	// A tap on a bar's title goes back to the top, as the status bar does in a phone's own apps.
	$('list-title').addEventListener('click', () => home.scrollTo({ top: 0, behavior: canAnimate() ? 'smooth' : 'auto' }));
	$('title').addEventListener('click', () => transcript.scrollTo({ top: 0, behavior: canAnimate() ? 'smooth' : 'auto' }));
	document.addEventListener('touchstart', event => {
		if (swipe.open && !swipe.open.parentElement?.contains(event.target)) {
			swipe.close();
		}
	}, { passive: true });
}

async function start() {
	$('back-icon').innerHTML = icons.back;
	$('notify').innerHTML = icons.bell;
	$('new-chat').innerHTML = icons.compose;
	$('jump').innerHTML = icons.down;
	$('back').addEventListener('click', () => closeChat());
	$('notify').addEventListener('click', enablePush);
	$('new-chat').addEventListener('click', () => startChat(null, currentProfile()));
	document.documentElement.classList.toggle('standalone', navigator.standalone === true || window.matchMedia('(display-mode: standalone)').matches);
	watchViewport();
	watchScrolling();
	watchBackGesture();

	if (!window.isSecureContext || !crypto.subtle) {
		render();
		return;
	}

	if (location.hash.startsWith('#pair=')) {
		await beginPairing();
	}

	if ('serviceWorker' in navigator) {
		navigator.serviceWorker.register('sw.js').catch(() => {});
		navigator.serviceWorker.addEventListener('message', event => {
			if (typeof event.data?.open === 'string') {
				openChat(event.data.open);
			}
		});
	}

	// A pairing link opened in a tab that already shows the page changes only its fragment.
	window.addEventListener('hashchange', () => {
		if (location.hash.startsWith('#pair=')) {
			beginPairing().then(() => state.pairing ? render() : route(), reportFailure);
		} else {
			route();
		}
	});
	// A hidden page detaches its chat, so the host sends this device web pushes meanwhile; it attaches again when shown.
	document.addEventListener('visibilitychange', () => {
		const chat = state.chat;
		if (document.hidden) {
			if (chat && (chat.attached || chat.buffer) && state.rpc) {
				chat.attempt++;
				chat.attached = false;
				chat.buffer = null;
				state.rpc.request('detach', { ch: chat.id }).catch(() => {});
			}
			return;
		}
		if (!state.rpc) {
			state.retryDelay = 1000;
			connect();
		} else if (chat && state.connected && !chat.attached && !chat.buffer) {
			attachChat(chat);
		}
	});
	window.addEventListener('online', () => {
		if (!state.rpc) {
			state.retryDelay = 1000;
			connect();
		}
	});

	try {
		const host = await readHost();
		state.paired = Boolean(host);
		useHost(host?.hostId ?? null);
		applyTheme(host?.theme);
	} catch (error) {
		showBanner('This browser cannot keep Loom\'s key: ' + error.message, true);
	}
	state.ready = true;
	route();
	if (!state.pairing) {
		connect();
	}
}

// Reads the pairing link in the address's fragment and removes it, with its secret, from the address bar and the history at once.
async function beginPairing() {
	const payload = location.hash.slice('#pair='.length);
	history.replaceState(null, '', location.pathname + location.search);
	state.pairing = await readPairingLink(payload);
	state.pairError = '';
	if (!state.pairing) {
		showBanner('The pairing link is damaged. Show a new one on the host.', true);
	}
}

start();
