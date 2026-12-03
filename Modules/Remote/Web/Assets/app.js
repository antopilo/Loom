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
	// The subagents each chat's agent lists, by chat.
	agents: new Map(),
	searching: false,
	scratchOpen: false,
	// Project icons read from the host's disk, by folder: a data address, null for none, or a promise while it is looked for.
	icons: new Map(),
	// Files a chat shows, such as attached images, read from the host's disk, by path: a data address, null when unreadable, or a promise.
	files: new Map(),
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
		refreshPush(rpc).catch(() => {});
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
	state.agents = new Map();
	state.browserTabs = new Map();
	state.chat = null;
	state.icons = new Map();
	state.files = new Map();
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
	rpc.on('agents', frame => receiveListPush(rpc, frame));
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
	if (frame.t === 'agents') {
		const agents = Array.isArray(frame.agents) ? frame.agents : [];
		if (agents.length > 0) {
			state.agents.set(toGuidN(frame.ch), agents);
		} else {
			state.agents.delete(toGuidN(frame.ch));
		}
		renderListSoon();
		return;
	}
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
	state.agents = new Map(Object.entries(snapshot.agents && typeof snapshot.agents === 'object' ? snapshot.agents : {})
		.filter(([, agents]) => Array.isArray(agents) && agents.length > 0).map(([id, agents]) => [toGuidN(id), agents]));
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
				update({ title: args.title });
				break;
			case 'SetAutomaticTitle':
				// The host cleans a model's title and reads its emoji from it, so the page takes both from the host.
				requestSync();
				break;
			case 'SetArchived':
				update({ isArchived: Boolean(args.isArchived) });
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
	return { id, seq: -1, attempt: 0, messages: [], tools: new Map(), intents: {}, session: null, attached: false, buffer: null, missing: false, composer: '', attachments: [], lastSent: '', inputs: new Map(), picks: new Map(), open: new Set(), openRevision: 0 };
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
			// Whether the agent works changes the working line, waiting tools and the turn's change card.
			renderTranscriptSoon();
			break;
		case 'msg':
			updateMessage(chat, frame.m);
			break;
		case 'msgs':
			chat.messages = Array.isArray(frame.m) ? frame.m : [];
			renderTranscriptSoon();
			break;
		case 'tool':
			if (frame.f == null) {
				chat.tools.delete(frame.id);
			} else {
				chat.tools.set(frame.id, frame.f);
			}
			renderTranscriptSoon();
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

// Safari on an iPhone or iPad sends notifications only to a page added to the Home Screen; in a tab the bell says how.
const needsHomeScreen = () => !canPush() && navigator.standalone === false;

// What a subscription needs, read on connect: Safari subscribes only when the tap calls it at once, with no wait before it.
const push = { registration: null, key: null };

async function preparePush(rpc) {
	push.registration = await navigator.serviceWorker.ready;
	push.key = decodeBase64Url((await rpc.request('push.key')).key);
}

// Sends the browser's subscription to the host, which keeps it for this device.
async function sendSubscription(rpc, subscription) {
	const json = subscription.toJSON();
	await rpc.request('push.subscribe', { endpoint: json.endpoint, p256dh: json.keys.p256dh, auth: json.keys.auth });
	if (state.rpc !== rpc) {
		return;
	}
	state.pushOn = true;
	renderHeader();
}

// Turns notifications on from the bell: the subscription starts in the tap itself, which asks for the permission too.
function enablePush() {
	if (needsHomeScreen()) {
		showBanner('To get notifications, tap Share › Add to Home Screen, then open Loom from its icon.', true);
		return;
	}
	const rpc = state.rpc;
	if (!rpc || !push.registration || !push.key) {
		showBanner('Notifications are not ready yet. Try again in a moment.', true);
		return;
	}
	if (Notification.permission === 'denied') {
		showBanner('Notifications are blocked for Loom. Turn them on in Settings › Notifications › Loom.', true);
		return;
	}
	push.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: push.key })
		.then(subscription => sendSubscription(rpc, subscription))
		.then(() => showBanner(null), error => reportFailure(error.name === 'NotAllowedError'
			? new RemoteError('denied', 'Notifications were not allowed. Turn them on in Settings › Notifications › Loom.')
			: error));
}

// Sends the subscription again on each connect, so the host has it even after it lost it; one made for another host key is made again.
async function refreshPush(rpc) {
	if (!canPush()) {
		return;
	}
	await preparePush(rpc);
	if (Notification.permission !== 'granted') {
		return;
	}
	let subscription = await push.registration.pushManager.getSubscription();
	if (subscription && !sameBytes(subscription.options?.applicationServerKey, push.key)) {
		await subscription.unsubscribe();
		subscription = null;
	}
	subscription ??= await push.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: push.key });
	await sendSubscription(rpc, subscription);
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

// Icons drawn after Loom's own (Segoe Fluent glyphs on the desktop), as strokes, since a phone has no Segoe font.
const icons = {
	back: '<svg viewBox="0 0 12 20"><path d="M10 2 2 10l8 8"/></svg>',
	bell: '<svg viewBox="0 0 24 24"><path d="M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9"/><path d="M10.3 21a1.94 1.94 0 0 0 3.4 0"/></svg>',
	plus: '<svg viewBox="0 0 16 16"><path d="M8 3v10M3 8h10"/></svg>',
	search: '<svg viewBox="0 0 16 16"><circle cx="7" cy="7" r="4.5"/><path d="m10.5 10.5 3 3"/></svg>',
	chevron: '<svg viewBox="0 0 12 12"><path d="M4.25 2.5 7.75 6 4.25 9.5"/></svg>',
	down: '<svg viewBox="0 0 24 24"><path d="M12 5v14M6 13l6 6 6-6"/></svg>',
	pin: '<svg viewBox="0 0 16 16"><path d="M8 11v3.5M5.5 2.5h5l-.7 4 2.2 2.2V11H4v-2.3l2.2-2.2z"/></svg>',
	chat: '<svg viewBox="0 0 16 16"><path d="M3 3.5h10a1 1 0 0 1 1 1v6a1 1 0 0 1-1 1H7l-3 2.5v-2.5H3a1 1 0 0 1-1-1v-6a1 1 0 0 1 1-1z"/></svg>',
	branch: '<svg viewBox="0 0 16 16"><circle cx="4.5" cy="3.5" r="1.5"/><circle cx="4.5" cy="12.5" r="1.5"/><circle cx="11.5" cy="5.5" r="1.5"/><path d="M4.5 5v6M11.5 7c0 2.5-2 3.5-5 4.2"/></svg>',
	arrow: '<svg viewBox="0 0 14 14"><path d="M7 12V2.5M2.75 6.75 7 2.5l4.25 4.25"/></svg>',
	bulb: '<svg viewBox="0 0 14 14"><path d="M5.2 11h3.6M5.6 12.8h2.8M4.8 9.2C3.7 8.4 3 7.3 3 6a4 4 0 0 1 8 0c0 1.3-.7 2.4-1.8 3.2-.3.2-.4.5-.4.8v1H5.2v-1c0-.3-.1-.6-.4-.8z"/></svg>',
	file: '<svg viewBox="0 0 14 14"><path d="M3.5 1.5h4.5l3 3v8h-7.5zM8 1.5v3h3"/></svg>',
	terminal: '<svg viewBox="0 0 14 14"><rect x="1.5" y="2.5" width="11" height="9" rx="1.5"/><path d="m4 5.5 2 1.5-2 1.5M7.5 9h2.5"/></svg>',
	edit: '<svg viewBox="0 0 14 14"><path d="M9.5 2 12 4.5 5 11.5H2.5V9z"/></svg>',
	write: '<svg viewBox="0 0 14 14"><path d="M3 1.5h5.5l2.5 2.5v8.5H3zM5.5 8.5h3M7 7v3"/></svg>',
	find: '<svg viewBox="0 0 14 14"><circle cx="6" cy="6" r="3.8"/><path d="m9 9 3.2 3.2"/></svg>',
	globe: '<svg viewBox="0 0 14 14"><circle cx="7" cy="7" r="5.5"/><path d="M1.5 7h11M7 1.5c1.6 1.6 2.2 3.4 2.2 5.5S8.6 10.9 7 12.5C5.4 10.9 4.8 9.1 4.8 7S5.4 3.1 7 1.5z"/></svg>',
	link: '<svg viewBox="0 0 14 14"><path d="M6 8a2.5 2.5 0 0 0 3.5 0l2-2a2.5 2.5 0 0 0-3.5-3.5l-.8.8M8 6a2.5 2.5 0 0 0-3.5 0l-2 2A2.5 2.5 0 0 0 6 11.5l.8-.8"/></svg>',
	agent: '<svg viewBox="0 0 14 14"><rect x="2.5" y="4" width="9" height="7.5" rx="2"/><path d="M7 1.5V4M5.2 7.5h.01M8.8 7.5h.01"/></svg>',
	ask: '<svg viewBox="0 0 14 14"><circle cx="7" cy="7" r="5.5"/><path d="M5.3 5.4a1.8 1.8 0 1 1 2.4 1.7c-.5.2-.7.6-.7 1.1M7 10.1h.01"/></svg>',
	clock: '<svg viewBox="0 0 14 14"><circle cx="7" cy="7" r="5.5"/><path d="M7 4v3l2 1.5"/></svg>',
	todo: '<svg viewBox="0 0 14 14"><path d="m2 3.5 1 1 1.8-2M2 8.5l1 1 1.8-2M7 3.5h5M7 8.5h5"/></svg>',
	script: '<svg viewBox="0 0 14 14"><path d="m4.5 4-3 3 3 3M9.5 4l3 3-3 3"/></svg>',
	panels: '<svg viewBox="0 0 14 14"><rect x="1.5" y="2.5" width="11" height="9" rx="1.5"/><path d="M6 2.5v9"/></svg>',
	tool: '<svg viewBox="0 0 14 14"><path d="M8.5 2.2a3 3 0 0 0 3.3 3.3L6 11.3a1.4 1.4 0 0 1-2-2l5.8-5.8a3 3 0 0 0-1.3-1.3z"/></svg>',
	check: '<svg viewBox="0 0 14 14"><path d="M4.4 7.3 6.2 9.1 9.7 5.2"/></svg>',
	cross: '<svg viewBox="0 0 14 14"><path d="M4.8 4.8 9.2 9.2M9.2 4.8 4.8 9.2"/></svg>',
	stitch: '<svg viewBox="7 16 50 32" preserveAspectRatio="none"><path d="M8 36C16 22 24 46 32 32S48 18 56 28"/></svg>',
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
	node.append(...children.flat(Infinity).filter(child => child !== null && child !== undefined && child !== false));
	return node;
}

// Replaces a node's children, leaving out the parts a condition dropped.
function fill(node, ...children) {
	node.replaceChildren(...children.flat(Infinity).filter(child => child !== null && child !== undefined && child !== false));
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

// Formats a span of time as Loom does: "5s", "1m 05s", "1h 02m 03s".
function formatElapsed(milliseconds) {
	const total = Math.max(0, Math.floor(milliseconds / 1000));
	const pad = value => String(value).padStart(2, '0');
	if (total < 60) {
		return total + 's';
	}
	if (total < 3600) {
		return `${Math.floor(total / 60)}m ${pad(total % 60)}s`;
	}
	return `${Math.floor(total / 3600)}h ${pad(Math.floor(total / 60) % 60)}m ${pad(total % 60)}s`;
}

// A tool's duration as its footer shows it: tenths under a minute, as "5.5s".
function formatDuration(milliseconds) {
	return milliseconds < 60000 ? (Math.max(0, milliseconds) / 1000).toFixed(1) + 's' : formatElapsed(milliseconds);
}

// Formats a token count as the context meter does: "200K", "1M".
function formatTokens(count) {
	if (count >= 1000000) {
		return +(count / 1000000).toFixed(1) + 'M';
	}
	return count >= 1000 ? Math.round(count / 1000) + 'K' : String(count);
}

const findProject = id => state.projects.find(project => toGuidN(project.id) === toGuidN(id)) ?? null;

const plural = (count, one, many) => `${count} ${count === 1 ? one : many}`;

const baseName = path => String(path ?? '').replace(/[\\/]+$/, '').split(/[\\/]/).at(-1) ?? '';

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

const view = { home: '', chatId: null, rows: new Map(), dialogKey: '', composerMode: '', parts: null, stuck: true, sidebar: null, search: null };

// The push or pop the page itself started; a browser's own back gesture already animates, so its navigation shows at once.
const motion = { pending: '' };

const canAnimate = () => typeof Element.prototype.animate === 'function' && !window.matchMedia('(prefers-reduced-motion: reduce)').matches;

// A wide screen shows the sidebar and the chat side by side, as Loom on a PC does; a phone shows one page at a time.
const wideLayout = window.matchMedia('(min-width: 900px)');

// A home screen app on an iPhone has no back gesture of its own; in a browser tab the browser's gesture goes back instead.
const ownsBackGesture = () => navigator.standalone === true && !wideLayout.matches;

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
		chatPage.hidden = to === 0 && !wideLayout.matches;
	}, () => {});
}

function showChatPage(show) {
	const chatPage = $('chat-page');
	const kind = motion.pending;
	motion.pending = '';
	$('empty-chat').hidden = show;
	chatPage.classList.toggle('no-chat', !show);
	if (wideLayout.matches) {
		$('list-page').inert = false;
		chatPage.inert = false;
		chatPage.hidden = false;
		return;
	}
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

// Follows the visible part of the screen while the keyboard shows, so the prompt sits on it; otherwise the page fills the screen, since a home screen
// app's visual viewport can leave out the status bar and so leave a gap at the bottom.
function watchViewport() {
	const viewport = window.visualViewport;
	if (!viewport) {
		return;
	}
	const update = () => {
		const root = document.documentElement;
		const keyboard = window.innerHeight - viewport.height > 120;
		root.classList.toggle('keyboard', keyboard);
		if (keyboard) {
			root.style.setProperty('--app-top', viewport.offsetTop + 'px');
			root.style.setProperty('--app-bottom', Math.max(0, window.innerHeight - viewport.offsetTop - viewport.height) + 'px');
		} else {
			root.style.removeProperty('--app-top');
			root.style.removeProperty('--app-bottom');
		}
	};
	viewport.addEventListener('resize', update);
	viewport.addEventListener('scroll', update);
	update();
}

// Clocks on screen, such as a running tool's or the working line's, tick together while the page shows.
function tickClocks() {
	if (document.hidden) {
		return;
	}
	const now = Date.now();
	for (const clock of document.querySelectorAll('[data-since]')) {
		const elapsed = now - Number(clock.dataset.since);
		clock.textContent = clock.dataset.format === 'duration' ? formatDuration(elapsed) : formatElapsed(elapsed);
	}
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

// The sidebar's top row, as Loom's host switcher: the host's state dot and name; and the chat's title above the transcript.
function renderHeader() {
	const listing = state.paired && !state.pairing && window.isSecureContext;
	$('host').hidden = !listing;
	$('host-dot').className = 'host-dot ' + (state.connected ? (canControl() ? 'on' : 'view') : state.rpc || state.connecting ? 'connecting' : 'off');
	$('host-name').textContent = state.hostName || 'Loom';
	$('host-state').textContent = state.connected ? (canControl() ? '' : 'View only') : state.everConnected ? 'Reconnecting…' : 'Connecting…';
	const profiles = listProfiles();
	$('profile').hidden = !listing || profiles.length < 2;
	$('profile').textContent = currentProfile();
	$('notify').hidden = !(listing && state.connected && (canPush() || needsHomeScreen()));
	$('notify').classList.toggle('on', state.pushOn);
	$('notify').setAttribute('aria-label', state.pushOn ? 'Notifications are on' : 'Turn on notifications');
	const chat = state.chat;
	const info = chat ? state.conversations.get(chat.id) : null;
	document.title = chat && info ? info.title + ' · Loom' : 'Loom';
	$('title').textContent = chat ? info?.title || 'New chat' : '';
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

// Orders chats as Loom's sidebar does: pinned first, then those started since the user last arranged them, newest first, then the arranged ones.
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

// A project's emoji icon, the one the user picked for it.
const isEmojiIcon = icon => typeof icon === 'string' && icon.length > 0 && icon.length <= 16 && !/[\\/.:]/.test(icon);

// Where Loom looks for a project's image icon on the host (ProjectIcons.ListCandidates): the project's own .lokn/icon, an s&box checkout's
// program icon, then conventional images.
const iconExtensions = ['.png', '.jpg', '.jpeg', '.gif', '.webp'];
const iconStems = ['icon', 'logo', 'favicon', 'assets/icon', 'assets/logo', 'public/icon', 'public/logo', 'public/favicon', 'docs/icon', 'docs/logo'];

function listIconCandidates(directory) {
	const separator = directory.includes('\\') ? '\\' : '/';
	const join = relative => directory.replace(/[\\/]+$/, '') + separator + relative.replaceAll('/', separator);
	const images = stems => stems.flatMap(stem => iconExtensions.map(extension => join(stem + extension)));
	return [...images(['.lokn/icon']), join('addons/tools/assets/window/icon.png'), join('game/addons/tools/assets/window/icon.png'), ...images(iconStems)];
}

const imageTypes = { '.png': 'image/png', '.jpg': 'image/jpeg', '.jpeg': 'image/jpeg', '.gif': 'image/gif', '.webp': 'image/webp' };
const imageType = path => imageTypes[/\.[a-z0-9]+$/i.exec(path)?.[0].toLowerCase() ?? ''] ?? null;

// Reads an image from the host's disk as a data address, once per path; null when it cannot be read. Reading needs control.
function readHostImage(path) {
	if (!state.files.has(path)) {
		const rpc = state.rpc;
		const type = imageType(path);
		if (!rpc || !canControl() || !type) {
			return null;
		}
		state.files.set(path, rpc.request('fs.read', { path }).then(answer => {
			const data = typeof answer.data === 'string' ? `data:${type};base64,${answer.data}` : null;
			state.files.set(path, data);
			// The chat shows the file's chip until then; its rows build again with the image.
			if (data && state.chat) {
				state.chat.openRevision++;
				renderTranscriptSoon();
			}
			return data;
		}, () => {
			state.files.set(path, null);
			return null;
		}));
	}
	const known = state.files.get(path);
	return typeof known === 'string' ? known : null;
}

// A project's image icon from the host's disk, looked for once; the sidebar draws again when it is found.
function readProjectIcon(project) {
	const directory = String(project.directory ?? '');
	if (!directory || !state.rpc || !canControl()) {
		return null;
	}
	if (!state.icons.has(directory)) {
		const rpc = state.rpc;
		state.icons.set(directory, (async () => {
			for (const path of listIconCandidates(directory)) {
				const found = await rpc.request('fs.stat', { path }).catch(() => null);
				if (found?.exists && !found.dir) {
					state.icons.set(directory, path);
					readHostImage(path);
					await state.files.get(path);
					renderListSoon();
					return;
				}
			}
			state.icons.set(directory, null);
		})());
	}
	const path = state.icons.get(directory);
	return typeof path === 'string' ? readHostImage(path) : null;
}

const SCRATCH_LIMIT = 5;

// The sidebar as Loom draws it: New chat and search, a card per project with its chats grouped by worktree, then Scratch.
function renderList() {
	if (!state.paired || state.pairing) {
		return;
	}
	if (view.home !== 'list') {
		view.home = 'list';
		view.sidebar = element('div', { class: 'sidebar-rows' });
		const input = element('input', { type: 'search', placeholder: 'Search chats', 'aria-label': 'Search chats', autocomplete: 'off', autocorrect: 'off', spellcheck: 'false', enterkeyhint: 'search' });
		input.addEventListener('input', () => {
			state.search = input.value;
			renderList();
		});
		const searchRow = element('div', { class: 'search-row' },
			element('span', { class: 'glyph', html: icons.search }), input,
			element('button', { type: 'button', class: 'link-button', onclick: () => setSearching(false) }, 'Cancel'));
		const actions = element('div', { class: 'actions-row' },
			element('button', { type: 'button', class: 'new-chat', onclick: () => startChat(null, currentProfile()) },
				element('span', { class: 'glyph', html: icons.plus }), 'New chat'),
			element('button', { type: 'button', class: 'square-button', 'aria-label': 'Search chats', html: icons.search, onclick: () => setSearching(true) }));
		view.search = { input, searchRow, actions };
		$('home').replaceChildren(element('div', { class: 'sidebar' }, actions, searchRow, view.sidebar));
	}
	const { input, searchRow, actions } = view.search;
	searchRow.hidden = !state.searching;
	actions.hidden = state.searching;
	actions.querySelector('.new-chat').disabled = !(canControl() && state.connected);
	if (input.value !== state.search) {
		input.value = state.search;
	}

	const profile = currentProfile();
	const chats = [...state.conversations.values()].filter(info => info.hasChat !== false && !info.isArchived && info.profile === profile);
	const control = canControl() && state.connected;
	const query = state.search.trim().toLowerCase();
	if (state.searching && query) {
		const found = sortChats(chats.filter(info => (info.title || 'New chat').toLowerCase().includes(query)
			|| (findProject(info.projectId)?.name ?? '').toLowerCase().includes(query)));
		fill(view.sidebar,
			found.length > 0 ? element('div', { class: 'card' }, found.map(info => buildChatRow(info, 0, control, true))) : null,
			found.length === 0 ? element('p', { class: 'empty-note' }, 'No chats match.') : null);
		return;
	}

	const rows = [];
	const known = new Set();
	for (const project of state.projects.filter(item => item.profile === profile).sort((left, right) => (left.position ?? Infinity) - (right.position ?? Infinity))) {
		const id = toGuidN(project.id);
		known.add(id);
		rows.push(buildProjectCard(project, chats.filter(info => toGuidN(info.projectId) === id), control, profile));
	}
	const scratch = sortChats(chats.filter(info => !known.has(toGuidN(info.projectId))));
	if (scratch.length > 0 || rows.length === 0) {
		if (rows.length > 0) {
			rows.push(element('div', { class: 'separator' }));
		}
		const shown = state.scratchOpen ? scratch : scratch.filter((info, index) => index < SCRATCH_LIMIT || info.isPinned || toGuidN(info.id) === state.chat?.id);
		rows.push(element('section', { class: 'scratch' },
			element('div', { class: 'section-heading' }, 'Scratch'),
			shown.map(info => buildChatRow(info, 0, control)),
			scratch.length > SCRATCH_LIMIT ? element('button', { type: 'button', class: 'more-row', onclick: () => {
				state.scratchOpen = !state.scratchOpen;
				renderList();
			} }, state.scratchOpen ? 'Show less' : `View all (${scratch.length})`) : null,
			scratch.length === 0 ? element('p', { class: 'empty-note' }, state.connected ? 'Start a chat or add a project to organize your work.' : `Waiting for ${state.hostName || 'the host'}'s chats…`) : null));
	}
	rows.push(renderBrowserTabs());
	fill(view.sidebar, rows);
	// Chats seen once enter with motion when they first show later, such as one just started; the first list after connecting enters at rest.
	if (state.connected) {
		view.seenChats ??= new Set();
		for (const id of state.conversations.keys()) {
			view.seenChats.add(id);
		}
	}
}

function setSearching(searching) {
	state.searching = searching;
	state.search = '';
	renderList();
	if (searching) {
		view.search.input.focus();
	}
}

// A project's card: its icon and name in Loom's heading face, then its chats, grouped under their worktrees once any chat works in one.
function buildProjectCard(project, chats, control, profile) {
	const id = toGuidN(project.id);
	const groups = new Map();
	for (const info of sortChats(chats)) {
		const key = info.worktree ? String(info.worktree).toLowerCase() : '';
		if (!groups.has(key)) {
			groups.set(key, { worktree: info.worktree ?? null, items: [] });
		}
		groups.get(key).items.push(info);
	}
	const split = [...groups.keys()].some(key => key !== '');
	const ordered = [...groups.values()].sort((left, right) => (left.worktree ? 0 : 1) - (right.worktree ? 0 : 1));
	const image = readProjectIcon(project);
	return element('section', { class: 'card project' },
		element('div', { class: 'project-heading' },
			image ? element('img', { class: 'project-image', src: image, alt: '' })
				: isEmojiIcon(project.icon) ? element('span', { class: 'project-icon' }, project.icon) : null,
			element('span', { class: 'project-name' }, project.name),
			control ? element('button', { type: 'button', class: 'row-button', 'aria-label': `New chat in ${project.name}`, html: icons.plus, onclick: () => startChat(id, profile) }) : null),
		ordered.map(group => [
			split ? element('div', { class: 'worktree' }, element('span', { class: 'glyph', html: icons.branch }),
				element('span', {}, group.worktree ? baseName(group.worktree) : 'main checkout')) : null,
			group.items.map(info => buildChatRow(info, split ? 2 : 1, control)),
		]),
		chats.length === 0 ? element('div', { class: 'empty-row' }, 'No chats') : null);
}

// One chat: its emoji, or the chat glyph, its title, and at the end its state: the working stitch, the waiting dot or the pin; its agent's
// subagents follow it.
function buildChatRow(info, depth, control, showProject = false) {
	const id = toGuidN(info.id);
	const working = state.working.has(id);
	const waiting = state.waiting.has(id);
	const project = showProject ? findProject(info.projectId) : null;
	const mark = working ? element('span', { class: 'stitch', html: icons.stitch })
		: waiting ? element('span', { class: 'waiting-dot', title: 'Waiting for you' })
			: info.isPinned ? element('span', { class: 'glyph pin', html: icons.pin })
				: null;
	const row = element('button', {
		class: 'chat-row depth-' + depth + (state.chat?.id === id ? ' selected' : '') + (view.seenChats && !view.seenChats.has(id) ? ' enter' : ''), type: 'button',
		'aria-label': (info.title || 'New chat') + (working ? ', working' : waiting ? ', waiting for you' : info.isPinned ? ', pinned' : ''),
		onclick: () => {
			if (!swipe.consume(row)) {
				openChat(id);
			}
		},
	},
	info.emoji ? element('span', { class: 'emoji' }, info.emoji) : element('span', { class: 'glyph', html: icons.chat }),
	element('span', { class: 'chat-title' }, info.title || 'New chat', project ? element('span', { class: 'chat-project' }, '  ' + project.name) : null),
	element('span', { class: 'state' }, mark));
	const agents = (state.agents.get(id) ?? []).map(agent => buildAgentRow(agent, depth));
	const wrapped = control ? swipe.wrap(row, info.isPinned ? 'Unpin' : 'Pin', () => setPinned(info, !info.isPinned)) : row;
	return agents.length > 0 ? [wrapped, ...agents] : wrapped;
}

// A subagent under its chat: a dot for how it does, its name and how long it ran.
function buildAgentRow(agent, depth) {
	const status = String(agent.status ?? '');
	const active = status === 'running' || status === 'pending';
	const started = Date.parse(agent.started);
	const ended = Date.parse(agent.ended);
	const clock = Number.isNaN(started) ? null : active
		? element('span', { class: 'agent-clock running', 'data-since': String(started) }, formatElapsed(Date.now() - started))
		: element('span', { class: 'agent-clock' }, formatElapsed((Number.isNaN(ended) ? Date.now() : ended) - started));
	const kind = status === 'running' ? 'running' : status === 'failed' || status === 'aborted' ? 'failed' : status === 'completed' ? 'done' : 'pending';
	return element('div', { class: 'agent-row depth-' + depth, title: agent.task || null },
		element('span', { class: 'agent-mark ' + kind }),
		element('span', { class: 'agent-name' + (active ? ' active' : '') }, agent.id || agent.agent || 'agent'),
		clock);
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
	width: 80,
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
	return element('section', { class: 'scratch', 'aria-label': 'Browser tabs' },
		element('div', { class: 'section-heading' }, 'Browser tabs'),
		tabs.map(tab => element('div', { class: 'chat-row depth-0 static', title: tab.url },
			element('span', { class: 'glyph', html: icons.globe }),
			element('span', { class: 'chat-title' }, tab.title || tab.url || 'New tab', element('span', { class: 'chat-project' }, '  ' + formatTabHost(tab.url))),
			element('span', { class: 'state' }, tab.loading ? element('span', { class: 'spinner small' }) : null))),
		element('p', { class: 'section-note' }, 'Open on a computer: pages show in Loom\u2019s Browser panel there.'));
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
		view.rows = new Map();
		view.seenRows = null;
		view.dialogKey = '';
		view.composerMode = '';
		view.stuck = true;
		$('transcript-column').replaceChildren();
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

let transcriptTimer = 0;

// Streaming sends the whole message many times a second; the transcript is laid out again at most once a frame.
function renderTranscriptSoon() {
	if (transcriptTimer) {
		return;
	}
	transcriptTimer = requestAnimationFrame(() => {
		transcriptTimer = 0;
		renderTranscript();
	});
}

// Stores a new or changed message; streaming changes the same message many times, so the layout waits for the next frame.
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
	renderTranscriptSoon();
}

// Reasoning, tool calls and blank text are the steps of the agent's work, drawn one line each along a rail; to-do updates stay apart.
const isStepBlock = block => block?.type === 'thinking' ? Boolean(block.thinking?.trim())
	: block?.type === 'toolCall' ? !['todo', 'todo_write'].includes(block.name)
		: block?.type === 'text' && !block.text?.trim();

// What the transcript is built from: each message's results, owners and creation times, read once per layout.
function readTranscript(chat) {
	const results = new Map();
	const owners = new Map();
	for (const message of chat.messages) {
		const rich = message.richContent;
		if (message.role === 'toolResult' && rich?.toolCallId) {
			results.set(rich.toolCallId, message);
		}
		if (message.role === 'assistant' && Array.isArray(rich?.content)) {
			for (const block of rich.content) {
				if (block?.type === 'toolCall' && block.id) {
					owners.set(block.id, message);
				}
			}
		}
	}
	return { results, owners };
}

// Lays the transcript out as Loom does: a row per user prompt, per run of prose and per step; steps in a row are joined by the rail.
// Rows of a message whose content, tools and opened parts did not change are kept, so streaming rebuilds only the message that grows.
function renderTranscript() {
	const chat = state.chat;
	if (!isShowing(chat)) {
		return;
	}
	const transcript = $('transcript');
	const column = $('transcript-column');
	const stick = view.stuck || isNearBottom(transcript) || column.childElementCount === 0;
	if (chat.missing) {
		column.replaceChildren(element('p', { class: 'empty-note' }, 'This chat no longer exists on the host.'));
		return;
	}
	const facts = readTranscript(chat);
	const busy = Boolean(chat.session?.isBusy);
	const rows = [];
	const kept = new Map();
	let turn = null;
	const changes = new Map();
	const addChanges = () => {
		if (turn && changes.size > 0) {
			rows.push(buildChanges(chat, turn, [...changes.values()]));
		}
		changes.clear();
	};
	for (const message of chat.messages) {
		if (message.role === 'user') {
			addChanges();
			turn = message;
		}
		turn ??= message;
		if (message.role === 'toolResult' && facts.owners.has(message.richContent?.toolCallId)) {
			continue;
		}
		const signature = computeSignature(chat, message, facts, busy);
		let entry = view.rows.get(message.id);
		if (!entry || entry.message !== message || entry.signature !== signature) {
			entry = { message, signature, rows: buildMessageRows(chat, message, facts) };
			entry.rows.forEach((row, index) => row.dataset.key = message.id + ':' + index);
		}
		kept.set(message.id, entry);
		rows.push(...entry.rows);
		for (const file of readTurnChanges(chat, message, facts)) {
			const known = changes.get(file.path) ?? { path: file.path, added: 0, removed: 0 };
			known.added += file.added;
			known.removed += file.removed;
			changes.set(file.path, known);
		}
	}
	if (!busy) {
		addChanges();
	} else {
		rows.push(buildWorking(chat, facts));
	}
	view.rows = kept;
	if (chat.messages.length === 0 && chat.attached) {
		rows.push(element('p', { class: 'empty-note' }, canControl() ? 'Message Omp to start.' : 'No messages yet.'));
	}
	reconcile(column, rows);
	joinSteps(rows);
	animateRows(chat, rows);
	if (stick) {
		scrollToEnd();
	}
}

// Rows new since the chat's history loaded fade and rise in once, as Loom's do; the history itself, and rows built again, show at rest.
function animateRows(chat, rows) {
	const keys = rows.map(row => row.dataset.key).filter(Boolean);
	if (view.seenRows && canAnimate()) {
		for (const row of rows) {
			if (row.dataset.key && !view.seenRows.has(row.dataset.key)) {
				row.animate([{ opacity: 0, transform: 'translateY(6px)' }, { opacity: 1, transform: 'none' }], { duration: 220, easing: 'ease-out' });
			}
		}
	}
	if (chat.attached) {
		view.seenRows ??= new Set();
		keys.forEach(key => view.seenRows.add(key));
	}
}

// Puts the wanted rows in place, moving only the nodes that differ, so the rows already on screen keep their state.
function reconcile(parent, nodes) {
	nodes.forEach((node, index) => {
		if (parent.children[index] !== node) {
			parent.insertBefore(node, parent.children[index] ?? null);
		}
	});
	while (parent.children.length > nodes.length) {
		parent.lastElementChild.remove();
	}
}

// One line in the gutter joins a run of steps, from the first step's mark to the last one's.
function joinSteps(rows) {
	rows.forEach((row, index) => {
		const step = row.classList.contains('step-row');
		row.classList.toggle('joins-above', step && rows[index - 1]?.classList.contains('step-row') === true);
		row.classList.toggle('joins-below', step && rows[index + 1]?.classList.contains('step-row') === true);
	});
}

// What a message's rows show besides the message itself: its tools' states and results, and which of its parts the reader opened.
function computeSignature(chat, message, facts, busy) {
	const content = message.role === 'assistant' && Array.isArray(message.richContent?.content) ? message.richContent.content : [];
	let signature = String(chat.openRevision);
	for (const block of content) {
		if (block?.type === 'toolCall') {
			const live = chat.tools.get(block.id);
			signature += '|' + (facts.results.get(block.id)?.id ?? '') + ':' + (live ? live.type + ':' + (live.update || live.partialResult ? JSON.stringify(live.partialResult ?? live.update).length : 0) : '') + (busy ? 'b' : '');
		}
	}
	return signature;
}

function buildMessageRows(chat, message, facts) {
	const rich = message.richContent && typeof message.richContent === 'object' ? message.richContent : null;
	switch (message.role) {
		case 'user':
			return [buildPrompt(rich && 'content' in rich ? rich.content : message.text || '')];
		case 'assistant':
			return buildAssistantRows(chat, message, rich, facts);
		case 'toolResult':
			return [buildStepRow(buildTool(chat, { id: rich?.toolCallId ?? message.id, name: rich?.toolName ?? 'Tool result' }, message, message))];
		case 'custom':
			return rich?.display === true ? [element('div', { class: 'row prose' }, element('div', { class: 'role' }, 'Notice'), markdownBlock(readContentText(rich.content) || message.text))] : [];
		case 'command':
			return [element('div', { class: 'row prose' }, element('div', { class: 'role' }, rich?.command ?? 'Command'), markdownBlock(message.text))];
		default:
			return message.text ? [element('div', { class: 'row prose' }, element('div', { class: 'role' }, message.role), markdownBlock(message.text))] : [];
	}
}

function buildAssistantRows(chat, message, rich, facts) {
	const rows = [];
	if (!Array.isArray(rich?.content)) {
		const text = typeof rich?.content === 'string' ? rich.content : message.text;
		if (text) {
			rows.push(element('div', { class: 'row prose' }, markdownBlock(text)));
		}
	} else {
		const blocks = rich.content;
		let prose = null;
		for (let index = 0; index < blocks.length; index++) {
			const block = blocks[index];
			if (isStepBlock(block)) {
				prose = null;
				if (block.type === 'text') {
					continue;
				}
				if (block.type === 'thinking') {
					rows.push(buildStepRow(buildThinking(chat, message.id + ':' + index, block.thinking), 'thinking'));
					continue;
				}
				if (block.name === 'read') {
					// Reads in a row show as one line over a chip per file; blank text between them does not split them.
					const reads = [block];
					while (index + 1 < blocks.length && (blocks[index + 1]?.type === 'toolCall' && blocks[index + 1].name === 'read' || (blocks[index + 1]?.type === 'text' && !blocks[index + 1].text?.trim()))) {
						index++;
						if (blocks[index].type === 'toolCall') {
							reads.push(blocks[index]);
						}
					}
					rows.push(buildStepRow(buildReads(chat, message, reads, facts)));
					continue;
				}
				rows.push(buildStepRow(appendToolImages(buildTool(chat, block, facts.results.get(block.id), message), chat, block.id, facts.results.get(block.id))));
				continue;
			}
			if (block?.type === 'toolCall') {
				prose = null;
				rows.push(element('div', { class: 'row card-row' }, buildTodo(chat, block, facts.results.get(block.id))));
				continue;
			}
			if (!prose) {
				prose = element('div', { class: 'row prose' });
				rows.push(prose);
			}
			if (block?.type === 'text') {
				prose.append(markdownBlock(block.text));
			} else if (block?.type === 'image') {
				prose.append(buildImageBlock(block));
			}
		}
	}
	if (rich?.stopReason === 'error') {
		rows.push(element('div', { class: 'row prose failure' }, rich.errorMessage || 'The model provider failed.'));
	}
	return rows;
}

// A step: its mark sits in the gutter on the rail, its line and body on the reading column's edge.
function buildStepRow(step, kind = '') {
	const row = element('div', { class: 'row step-row ' + kind }, element('span', { class: 'rail' }), step);
	return row;
}

// Matches a quoted @"path" mention as Loom writes an attachment into a prompt, with the image number before it (ChatContent.ComposePrompt).
const mentionPattern = /(?:#(\d+) )?@"([^"]+)"/g;

// The user's prompt as a bubble: its text without the attachment mentions, then the attached files, images as thumbnails and others as chips.
function buildPrompt(content) {
	const text = Array.isArray(content) ? content.filter(block => block?.type === 'text').map(block => block.text ?? '').join('\n') : readContentText(content);
	const mentions = [...text.matchAll(mentionPattern)].map(match => ({ number: Number(match[1] ?? 0), path: match[2] }))
		.filter((mention, index, all) => all.findIndex(other => other.path.toLowerCase() === mention.path.toLowerCase()) === index);
	const prose = mentions.length > 0 ? text.replace(mentionPattern, '').trim() : text;
	const images = Array.isArray(content) ? content.filter(block => block?.type === 'image') : [];
	return element('div', { class: 'row user' }, element('div', { class: 'bubble' },
		prose ? element('div', { class: 'bubble-text' }, prose) : null,
		mentions.length > 0 || images.length > 0 ? element('div', { class: 'sent-files' },
			mentions.map(mention => buildSentFile(mention.path, mention.number)), images.map(buildImageBlock)) : null));
}

// An attached file: an image's thumbnail once read from the host, with the number the prompt names it by, else a chip with its name.
function buildSentFile(path, number) {
	const image = readHostImage(path);
	if (image) {
		return element('button', { type: 'button', class: 'sent-image', 'aria-label': baseName(path), onclick: () => showImage(image) },
			element('img', { src: image, alt: baseName(path) }), number > 0 ? element('span', { class: 'image-number' }, '#' + number) : null);
	}
	return element('span', { class: 'file-chip' }, element('span', { class: 'glyph', html: icons.file }), element('span', { class: 'file-name' }, baseName(path)));
}

// An image a message carries, such as a screenshot a tool returned; a tap shows it full size.
function buildImageBlock(block) {
	const type = typeof block?.mimeType === 'string' && /^image\/[a-z0-9.+-]+$/i.test(block.mimeType) ? block.mimeType : null;
	if (!type || typeof block.data !== 'string' || !/^[A-Za-z0-9+/=\s]+$/.test(block.data)) {
		return element('span', { class: 'file-chip' }, element('span', { class: 'glyph', html: icons.file }), element('span', { class: 'file-name' }, 'Image'));
	}
	const source = `data:${type};base64,${block.data.replace(/\s+/g, '')}`;
	return element('button', { type: 'button', class: 'sent-image', 'aria-label': 'Image', onclick: () => showImage(source) }, element('img', { src: source, alt: '' }));
}

// The images a tool returned stay in view under its line, as Loom shows a screenshot.
function appendToolImages(node, chat, callId, result) {
	const content = readToolResult(chat, callId, result)?.content;
	const images = Array.isArray(content) ? content.filter(block => block?.type === 'image') : [];
	if (images.length > 0) {
		node.append(element('div', { class: 'tool-images' }, images.map(buildImageBlock)));
	}
	return node;
}

// Shows an image over the page, full size; a tap anywhere closes it.
function showImage(source) {
	const overlay = element('div', { class: 'lightbox', role: 'dialog', 'aria-label': 'Image', onclick: () => overlay.remove() }, element('img', { src: source, alt: '' }));
	document.body.append(overlay);
	if (canAnimate()) {
		overlay.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 220, easing: 'ease-out' });
	}
}

// Opens or closes a part of the transcript the reader tapped; what is open lives on the chat, since rows are built again as they change. What opens
// rises into place, as in Loom.
function flipOpen(chat, key) {
	const opening = !chat.open.delete(key);
	if (opening) {
		chat.open.add(key);
	}
	chat.openRevision++;
	view.stuck = false;
	const tapped = view.tappedRow;
	renderTranscript();
	const row = tapped ? [...$('transcript-column').children].find(node => node.dataset.key === tapped) : null;
	if (opening && row && canAnimate()) {
		for (const body of row.querySelectorAll('.tool-body, .diff-card, .todo-card, .code-preview, .bash-output, .changes-file')) {
			body.animate([{ opacity: 0, transform: 'translateY(6px)' }, { opacity: 1, transform: 'none' }], { duration: 220, easing: 'ease-out' });
		}
	}
}

const THINKING_PREVIEW = 320;

// Reasoning reads as dimmed italic text by a bulb; long reasoning shows its start until the reader taps it.
function buildThinking(chat, key, text) {
	const long = text.length > THINKING_PREVIEW + 60;
	const open = chat.open.has(key);
	const shown = long && !open ? text.slice(0, THINKING_PREVIEW).trimEnd() + '…' : text;
	return element('div', {
		class: 'step thinking' + (long ? ' long' : ''), role: long ? 'button' : null, tabindex: long ? '0' : null, 'aria-label': 'Reasoning',
		onclick: long ? () => flipOpen(chat, key) : null,
	}, element('span', { class: 'mark', html: icons.bulb }), markdownBlock(shown));
}

// ---------- Tools, drawn as Loom draws them ----------

const PREVIEW_LINES = 8;
const PREVIEW_SLACK = 3;
const BASH_TAIL = 8;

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
	const root = String(info?.worktree || findProject(info?.projectId)?.directory || '').replace(/\\/g, '/').replace(/\/+$/, '');
	return root && shown.toLowerCase().startsWith(root.toLowerCase() + '/') ? shown.slice(root.length + 1) : shown;
}

// A path as its folder, muted, then its file name in bold and any line selector.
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

// The name of the glyph Loom draws for each tool, in the icon table.
function toolGlyph(name) {
	if (name.startsWith('shell_') || name.startsWith('workspace_')) {
		return 'panels';
	}
	return {
		read: 'file', write: 'write', edit: 'edit', ast_edit: 'edit', bash: 'terminal', ask: 'ask', wait: 'clock',
		eval: 'script', grep: 'find', glob: 'find', find: 'find', ast_grep: 'find', search: 'find', web_search: 'globe',
		fetch: 'link', web_fetch: 'link', task: 'agent', todo: 'todo', todo_write: 'todo',
	}[name] ?? 'tool';
}

// A step's mark in the gutter: the named glyph, a spinner while it runs, or a cross once it failed.
function buildMark(status, glyph) {
	if (status === 'running') {
		return element('span', { class: 'mark' }, element('span', { class: 'spinner' }));
	}
	return element('span', { class: 'mark' + (status === 'failed' ? ' failed' : ''), html: icons[status === 'failed' ? 'cross' : glyph] });
}

// The mark of a finished or dropped to-do task; pending and active ones draw theirs in CSS.
const todoGlyphs = { done: 'check', dropped: 'cross' };

function buildCounts(added, removed) {
	return [
		added > 0 ? element('span', { class: 'count add' }, '+' + added) : null,
		removed > 0 ? element('span', { class: 'count del' }, '−' + removed) : null,
	];
}

function buildChevron(open) {
	return element('span', { class: 'chevron' + (open ? ' open' : ''), html: icons.chevron });
}

// A tool's title, as "Bash  Checking the build": its name in bold, then what it does.
function buildTitle(name, detail, ...extra) {
	return element('span', { class: 'tool-title' }, element('b', {}, name), detail ? element('span', {}, detail) : null, ...extra);
}

// When a tool started and, once it ended, how long it took: from its call's message to its result's.
function readToolTimes(callMessage, result) {
	const start = Date.parse(callMessage?.createdAt);
	const end = Date.parse(result?.createdAt);
	return { start: Number.isNaN(start) ? null : start, took: Number.isNaN(start) || Number.isNaN(end) ? null : end - start };
}

// Code or output that shows its first lines, the last of them fading, until the reader asks for the rest.
function buildCode(chat, key, text, className = '') {
	const lines = stripAnsi(text).replace(/\r\n?/g, '\n').replace(/\n+$/, '').split('\n');
	const folds = lines.length > PREVIEW_LINES + PREVIEW_SLACK;
	const all = chat.open.has(key);
	const shown = all || !folds ? lines : lines.slice(0, PREVIEW_LINES);
	return element('div', { class: 'code-preview ' + className },
		element('pre', { class: 'code' + (folds && !all ? ' fade-tail' : '') }, shown.join('\n')),
		folds ? element('button', { type: 'button', class: 'disclosure small', onclick: () => flipOpen(chat, key) },
			all ? 'Show less' : `${plural(lines.length - PREVIEW_LINES, 'more line', 'more lines')} · Show all`, buildChevron(all)) : null);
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

// The files a message's finished edits and writes changed, with their counts, for the turn's change card.
function readTurnChanges(chat, message, facts) {
	const content = message.role === 'assistant' && Array.isArray(message.richContent?.content) ? message.richContent.content : [];
	const files = [];
	for (const block of content) {
		if (block?.type !== 'toolCall' || !['edit', 'ast_edit', 'write'].includes(block.name)) {
			continue;
		}
		const result = facts.results.get(block.id);
		if (!result) {
			continue;
		}
		for (const file of readDiffs(block.name, block.arguments ?? {}, readToolResult(chat, block.id, result))) {
			files.push({ path: file.path, added: file.rows.filter(row => row.kind === 'add').length, removed: file.rows.filter(row => row.kind === 'del').length });
		}
	}
	return files;
}

function buildDiff(chat, key, rows) {
	const folds = rows.length > PREVIEW_LINES + PREVIEW_SLACK;
	const all = chat.open.has(key);
	return element('div', { class: 'diff-card' },
		element('div', { class: 'diff-scroll' }, element('div', { class: 'diff-inner' + (folds && !all ? ' fade-tail' : '') },
			(all || !folds ? rows : rows.slice(0, PREVIEW_LINES)).map(row => row.kind === 'gap'
				? element('div', { class: 'diff-line gap' }, '…')
				: element('div', { class: 'diff-line ' + row.kind },
					element('span', { class: 'ln' }, String(row.number)),
					element('span', { class: 'src' }, row.code || ' '))))),
		folds ? element('button', { type: 'button', class: 'disclosure small inset', onclick: () => flipOpen(chat, key) },
			all ? 'Show less' : `${plural(rows.length - PREVIEW_LINES, 'more line', 'more lines')} · Show all`, buildChevron(all)) : null);
}

function buildTool(chat, call, result, callMessage) {
	const callId = call.id ?? '';
	const name = String(call.name ?? 'tool');
	const args = call.arguments && typeof call.arguments === 'object' ? call.arguments : {};
	const status = readToolStatus(chat, callId, result);
	const found = readToolResult(chat, callId, result);
	const intent = typeof chat.intents?.[callId] === 'string' && chat.intents[callId] ? chat.intents[callId] : typeof args.i === 'string' ? args.i : '';
	if (name === 'bash') {
		return buildBash(chat, callId, args, status, found, intent, readToolTimes(callMessage, result));
	}
	if (name === 'grep') {
		return buildGrep(chat, callId, args, status, found, intent);
	}
	const diffs = readDiffs(name, args, found);
	const path = readToolPath(args);
	const foldKey = 'fold:' + callId;
	// A diff shows at once and tapping the line folds it; other tools show their details on a tap.
	const open = diffs.length > 0 ? !chat.open.has(foldKey) : chat.open.has(callId);
	const verb = name.charAt(0).toUpperCase() + name.slice(1).replace(/_/g, ' ');
	const label = path && diffs.length <= 1
		? [element('span', {}, verb + '  '), buildPath(path), intent ? element('span', { class: 'note' }, '  ' + intent) : null]
		: [element('span', {}, intent || verb), element('span', { class: 'note' }, '  ' + (diffs.length > 0 ? diffs.map(file => baseName(file.path)).join(', ') : summarizeArguments(args)))];
	const added = diffs.reduce((sum, file) => sum + file.rows.filter(row => row.kind === 'add').length, 0);
	const removed = diffs.reduce((sum, file) => sum + file.rows.filter(row => row.kind === 'del').length, 0);
	const head = element('div', { class: 'step-head' },
		buildMark(status, toolGlyph(name)),
		element('button', { type: 'button', class: 'disclosure', 'aria-expanded': String(open), onclick: () => flipOpen(chat, diffs.length > 0 ? foldKey : callId) },
			element('span', { class: 'disclosure-label' }, label), buildChevron(open)),
		name === 'eval' && typeof args.language === 'string' ? element('span', { class: 'badge' }, args.language) : null,
		status === 'failed' ? element('span', { class: 'failed-note' }, 'Failed') : null,
		diffs.length === 1 && path ? element('span', { class: 'counts' }, buildCounts(added, removed)) : null);
	const node = element('div', { class: 'step tool' }, head);
	if (diffs.length > 0 && open) {
		diffs.forEach((file, index) => {
			if (diffs.length > 1) {
				node.append(element('div', { class: 'diff-title' }, buildPath(file.path),
					element('span', { class: 'counts' }, buildCounts(file.rows.filter(row => row.kind === 'add').length, file.rows.filter(row => row.kind === 'del').length))));
			}
			node.append(buildDiff(chat, callId + ':diff:' + index, file.rows));
		});
	} else if (open) {
		node.append(buildToolDetails(chat, callId, name, args, found));
	}
	return node;
}

// Bash's command, colored as a shell line: commands, flags, strings, and the pipes and redirections between them.
function buildCommand(command) {
	const spans = [];
	let expectCommand = true;
	for (const match of String(command).matchAll(/("(?:[^"\\]|\\.)*"|'[^']*')|(\d*>>?&?\d*|\|\||&&|[|;&<])|(\s+)|([^\s|;&<>"']+)/g)) {
		if (match[1]) {
			spans.push(element('span', { class: 'sh-string' }, match[1]));
			expectCommand = false;
		} else if (match[2]) {
			spans.push(element('span', { class: 'sh-operator' }, match[2]));
			expectCommand = /[|;&]/.test(match[2]);
		} else if (match[3]) {
			spans.push(match[3]);
		} else {
			const word = match[4];
			spans.push(expectCommand ? element('span', { class: 'sh-command' }, word) : word.startsWith('-') ? element('span', { class: 'sh-flag' }, word) : word);
			expectCommand = false;
		}
	}
	return spans;
}

// A shell command as Loom's box: the command, then the end of its output under an Expand pill, then how it ended and how long it took.
function buildBash(chat, callId, args, status, found, intent, times) {
	const open = chat.open.has(callId);
	const lines = readResultText(found).replace(/\n+$/, '').split('\n');
	const output = lines.length === 1 && !lines[0] ? [] : lines;
	const long = output.length > BASH_TAIL;
	const shown = open || !long ? output : output.slice(-BASH_TAIL);
	const clock = status === 'running' && times.start !== null
		? element('span', { class: 'clock', 'data-since': String(times.start), 'data-format': 'duration' }, formatDuration(Date.now() - times.start))
		: times.took !== null && status !== 'requested' ? element('span', { class: 'clock' }, formatDuration(times.took)) : null;
	const outcome = status === 'running' ? element('span', { class: 'outcome' }, 'Running')
		: status === 'failed' ? element('span', { class: 'outcome failed' }, '✗ Failed')
			: status === 'done' ? element('span', { class: 'outcome done' }, '✓ Done')
				: element('span', { class: 'outcome' }, 'Waiting');
	return element('div', { class: 'step tool' },
		element('div', { class: 'step-head' }, buildMark(status, 'terminal'), buildTitle('Bash', intent)),
		element('div', { class: 'bash-box' },
			element('pre', { class: 'bash-command' }, buildCommand(args.command ?? '')),
			shown.length > 0 ? element('div', { class: 'bash-output' },
				long ? element('button', { type: 'button', class: 'expand-pill', onclick: () => flipOpen(chat, callId) }, open ? 'Collapse' : 'Expand', buildChevron(open)) : null,
				element('pre', { class: 'code' + (long && !open ? ' fade-head' : '') }, shown.join('\n'))) : null,
			element('div', { class: 'bash-foot' }, outcome, clock)));
}

// A search as "Grep  “pattern”" with where it looked; a tap shows what it found.
function buildGrep(chat, callId, args, status, found, intent) {
	const open = chat.open.has(callId);
	const path = readToolPath(args);
	const node = element('div', { class: 'step tool' },
		element('div', { class: 'step-head' },
			buildMark(status, 'find'),
			element('button', { type: 'button', class: 'disclosure plain', 'aria-expanded': String(open), onclick: () => flipOpen(chat, callId) },
				buildTitle('Grep', '', element('span', { class: 'mono' }, `\u201C${args.pattern ?? ''}\u201D`), intent ? element('span', { class: 'note' }, intent) : null), buildChevron(open)),
			path ? element('span', { class: 'where' }, 'in ' + shortenPath(path)) : null));
	if (open) {
		node.append(buildToolDetails(chat, callId, 'grep', {}, found));
	}
	return node;
}

function buildToolDetails(chat, callId, name, args, found) {
	const parts = [];
	const code = name === 'eval' ? args.code : '';
	if (typeof code === 'string' && code) {
		parts.push(buildCode(chat, callId + ':code', code));
	} else if (name !== 'read' && name !== 'web_search') {
		const shown = Object.fromEntries(Object.entries(args).filter(([key]) => key !== 'i'));
		if (Object.keys(shown).length > 0) {
			parts.push(buildCode(chat, callId + ':args', JSON.stringify(shown, null, 2), 'quiet'));
		}
	}
	const output = readResultText(found);
	if (output) {
		parts.push(name === 'web_search' ? markdownBlock(output) : buildCode(chat, callId + ':output', output));
	}
	return element('div', { class: 'tool-body' }, parts.length > 0 ? parts : element('div', { class: 'note' }, 'No output yet.'));
}

// Reads in a row: "Read  N files" over a rounded chip per file; a chip shows that read's output.
function buildReads(chat, message, calls, facts) {
	const statuses = calls.map(call => readToolStatus(chat, call.id, facts.results.get(call.id)));
	const running = statuses.includes('running');
	const node = element('div', { class: 'step tool reads' },
		element('div', { class: 'step-head' }, buildMark(running ? 'running' : statuses.includes('failed') ? 'failed' : 'done', 'file'),
			buildTitle('Read', plural(new Set(calls.map(call => readToolPath(call.arguments ?? {}))).size, 'file', 'files'))),
		element('div', { class: 'chips' }, calls.map((call, index) => element('button', {
			type: 'button', class: 'chip ' + statuses[index] + (chat.open.has(call.id) ? ' open' : ''), 'aria-expanded': String(chat.open.has(call.id)),
			onclick: () => flipOpen(chat, call.id),
		}, statuses[index] === 'running' ? element('span', { class: 'spinner small' }) : element('span', { class: 'glyph', html: icons.file }),
		buildChipPath(readToolPath(call.arguments ?? {}) || 'file')))));
	for (const call of calls.filter(item => chat.open.has(item.id))) {
		const output = readResultText(readToolResult(chat, call.id, facts.results.get(call.id)));
		if (output) {
			node.append(buildCode(chat, call.id + ':output', output));
		}
	}
	return node;
}

// A chip's path: the file in green, any line range muted after it.
function buildChipPath(path) {
	const shown = shortenPath(path);
	const colon = shown.indexOf(':', shown.lastIndexOf('/') + 2);
	return [element('span', { class: 'chip-path' }, colon > 0 ? shown.slice(0, colon) : shown), colon > 0 ? element('span', { class: 'sel' }, shown.slice(colon)) : null];
}

// A to-do update stays in view as its own line: what changed in the plan, and how far it is.
function buildTodo(chat, call, result) {
	const status = readToolStatus(chat, call.id, result);
	const open = chat.open.has(call.id);
	const found = readToolResult(chat, call.id, result);
	const todos = readTodos(found?.details);
	const done = todos.filter(todo => todo.status === 'done').length;
	const node = element('div', { class: 'todo' },
		element('button', { type: 'button', class: 'disclosure', 'aria-expanded': String(open), onclick: () => flipOpen(chat, call.id) },
			buildMark(status, 'todo'),
			element('span', { class: 'disclosure-label' }, status === 'running' ? 'Updating tasks…' : status === 'failed' ? 'The todo update failed.' : 'Updated tasks'),
			todos.length > 0 ? element('span', { class: 'note' }, `${done}/${todos.length}`) : null,
			buildChevron(open)));
	if (open && todos.length > 0) {
		node.append(element('div', { class: 'todo-card' }, todos.map(todo => element('div', { class: 'todo-task ' + todo.status },
			element('span', { class: 'todo-mark ' + todo.status, html: icons[todoGlyphs[todo.status]] }),
			element('span', {}, todo.content)))));
	} else if (open) {
		node.append(buildToolDetails(chat, call.id, 'todo', {}, found));
	}
	return node;
}

// The tasks a to-do update reports, from its phases or its plain list, each as pending, active, done or dropped.
function readTodos(details) {
	const tasks = [];
	const add = list => {
		for (const task of Array.isArray(list) ? list : []) {
			const status = String(task?.status ?? '').toLowerCase();
			tasks.push({
				content: String(task?.content ?? task?.text ?? task?.title ?? ''),
				status: ['completed', 'done'].includes(status) ? 'done' : ['in_progress', 'running', 'active'].includes(status) ? 'active'
					: ['abandoned', 'cancelled', 'dropped', 'skipped'].includes(status) ? 'dropped' : 'pending',
			});
		}
	};
	if (Array.isArray(details?.phases)) {
		details.phases.forEach(phase => add(phase?.tasks));
	}
	add(details?.todos ?? details?.tasks);
	return tasks;
}

// After a turn that changed files: "Edited N files" with the counts, then the first files, as Loom's change card.
function buildChanges(chat, turn, files) {
	const key = 'changes:' + turn.id;
	const all = chat.open.has(key);
	const added = files.reduce((sum, file) => sum + file.added, 0);
	const removed = files.reduce((sum, file) => sum + file.removed, 0);
	return element('div', { class: 'row card-row' }, element('div', { class: 'changes-card' },
		element('div', { class: 'changes-head' },
			element('span', { class: 'changes-icon' }, '±'),
			element('div', {}, element('div', { class: 'changes-title' }, `Edited ${plural(files.length, 'file', 'files')}`), element('div', { class: 'counts' }, buildCounts(added, removed)))),
		(all ? files : files.slice(0, 3)).map(file => element('div', { class: 'changes-file' }, buildPath(file.path), element('span', { class: 'counts' }, buildCounts(file.added, file.removed)))),
		files.length > 3 ? element('button', { type: 'button', class: 'disclosure small inset', onclick: () => flipOpen(chat, key) },
			all ? 'Show fewer files' : `Show ${plural(files.length - 3, 'more file', 'more files')}`, buildChevron(all)) : null));
}

// While the agent works: Loom's stitch, what it does now in the accent color, and for how long.
function buildWorking(chat, facts) {
	let label = 'Working';
	const last = [...chat.messages].reverse().find(message => message.role === 'assistant');
	const blocks = Array.isArray(last?.richContent?.content) ? last.richContent.content : [];
	const running = [...blocks].reverse().find(block => block?.type === 'toolCall' && readToolStatus(chat, block.id, facts.results.get(block.id)) === 'running');
	if (running) {
		const intent = chat.intents?.[running.id] || running.arguments?.i;
		label = typeof intent === 'string' && intent ? intent : 'Running ' + running.name;
	} else if (blocks.at(-1)?.type === 'thinking') {
		label = 'Thinking';
	} else if (blocks.at(-1)?.type === 'text') {
		label = 'Writing';
	}
	const prompt = [...chat.messages].reverse().find(message => message.role === 'user');
	const since = Date.parse(prompt?.createdAt);
	return element('div', { class: 'row working', role: 'status' },
		element('span', { class: 'stitch', html: icons.stitch }),
		element('span', { class: 'working-label' }, label + '…'),
		Number.isNaN(since) ? null : element('span', { class: 'clock', 'data-since': String(since) }, formatElapsed(Date.now() - since)));
}

function renderSession() {
	const chat = state.chat;
	if (!isShowing(chat)) {
		return;
	}
	const session = chat.session ?? {};
	renderHeader();
	// The context the chat uses, as a line along the composer's top edge with its share and the window's size.
	const share = session.contextWindow > 0 && typeof session.contextTokens === 'number' ? Math.min(1, session.contextTokens / session.contextWindow) : 0;
	$('meter').hidden = !(session.contextWindow > 0);
	$('meter-fill').style.width = (share * 100).toFixed(1) + '%';
	$('meter-share').textContent = Math.round(share * 100) + '%';
	$('meter-window').textContent = session.contextWindow > 0 ? formatTokens(session.contextWindow) : '';
	$('meter').classList.toggle('due', Boolean(session.isCompacting) || share >= 0.85);
	const status = session.isBusy && session.status && session.status !== 'Ready' ? session.status : '';
	$('rail-status').textContent = status;
	$('rail-status').hidden = !status;
	$('rail-model').textContent = session.connectedModel ? session.connectedModel.split('/').at(-1) : '';
	renderQueue(chat, session);
	renderDialog(chat);
	renderComposer();
}

// The messages waiting for the agent, inside the prompt's frame: steering ones go into the running turn, queued ones after it.
function renderQueue(chat, session) {
	const rows = [
		...(session.queuedSteering ?? []).map(text => ['Steer', 'steer', text]),
		...(session.queuedFollowUps ?? []).map(text => ['Queued', 'queued', text]),
	];
	fill($('queue'), rows.map(([label, kind, text]) => element('div', { class: 'queued' },
		element('span', { class: 'queued-label ' + kind }, label),
		element('span', { class: 'queued-text' }, String(text).split('\n')[0]))));
	$('queue').hidden = rows.length === 0;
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

// The prompt as Loom draws it: a rounded frame holding the queued messages, the attached files and the prompt, with the attach button, the send mode
// and the round submit button.
function buildComposer(chat) {
	view.composerMode = composerMode();
	const slot = $('composer');
	if (view.composerMode === 'view') {
		view.parts = null;
		slot.replaceChildren(element('div', { class: 'view-only' }, 'View only. Allow control for this device in Loom\u2019s Remote access to send messages.'));
		return;
	}
	const input = element('textarea', { rows: '1', 'aria-label': 'Message', enterkeyhint: typesWithEnter() ? 'send' : 'enter' });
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
			// Ctrl+Enter does the other of queueing and steering, as in Loom.
			submitComposer(chat, event.ctrlKey || event.metaKey);
		}
	});
	// Pasted images and files attach, as in Loom.
	input.addEventListener('paste', event => {
		const files = [...(event.clipboardData?.files ?? [])];
		if (files.length > 0) {
			event.preventDefault();
			addAttachments(chat, files);
		}
	});
	const picker = element('input', { type: 'file', multiple: true, hidden: true, 'aria-hidden': 'true' });
	picker.addEventListener('change', () => {
		addAttachments(chat, [...picker.files]);
		picker.value = '';
	});
	const attach = element('button', { type: 'button', class: 'attach', 'aria-label': 'Attach files', html: icons.plus, onclick: () => picker.click() });
	const mode = element('button', {
		type: 'button', class: 'send-mode', title: 'Steer the running turn, or queue after it',
		onclick: () => {
			state.steer = !state.steer;
			renderComposer();
		},
	});
	const submit = element('button', {
		type: 'button', class: 'submit',
		onclick: () => {
			if (chat.session?.isBusy && !input.value.trim() && chat.attachments.length === 0) {
				callChat(chat, 'Stop').catch(reportFailure);
			} else {
				submitComposer(chat);
			}
		},
	}, element('span', { class: 'submit-arrow', html: icons.arrow }), element('span', { class: 'submit-stop' }), element('span', { class: 'submit-arc' }));
	const files = element('div', { class: 'attachments' });
	slot.replaceChildren(files, element('div', { class: 'prompt-row' }, attach, input, mode, submit), picker);
	view.parts = { input, mode, submit, files, resize };
	requestAnimationFrame(resize);
	renderAttachments(chat);
}

// While the agent works the submit button stops it, unless a message is typed or a file attached, which queues after the turn or steers it as the
// mode says.
function renderComposer() {
	const parts = view.parts;
	if (!parts || !isShowing(state.chat)) {
		return;
	}
	const session = state.chat.session ?? {};
	const busy = Boolean(session.isBusy);
	const typed = parts.input.value.trim().length > 0 || state.chat.attachments.length > 0;
	parts.input.placeholder = (session.dialogs ?? []).length > 0 ? 'Type your answer…'
		: busy ? (state.steer ? 'Steer… (Ctrl+Enter queues)' : 'Queue a message… (Ctrl+Enter steers)') : 'Message Omp…';
	parts.mode.hidden = !busy;
	parts.mode.textContent = state.steer ? 'Steer' : 'Queue';
	parts.mode.classList.toggle('on', state.steer);
	const stops = busy && !typed;
	parts.submit.classList.toggle('active', busy || typed);
	parts.submit.classList.toggle('stops', stops);
	parts.submit.disabled = !state.connected || (!busy && !typed);
	parts.submit.setAttribute('aria-label', stops ? 'Stop' : busy ? (state.steer ? 'Steer' : 'Queue') : 'Send');
}

// The files waiting to go with the next message: images as thumbnails, other files as chips, each uploading to the host at once.
function renderAttachments(chat) {
	const parts = view.parts;
	if (!parts || !isShowing(chat)) {
		return;
	}
	fill(parts.files, chat.attachments.map(item => element('div', { class: 'attachment' + (item.path ? '' : item.error ? ' failed' : ' uploading'), title: item.error || item.name },
		item.preview ? element('img', { src: item.preview, alt: item.name })
			: element('span', { class: 'file-chip' }, element('span', { class: 'glyph', html: icons.file }), element('span', { class: 'file-name' }, item.name)),
		!item.path && !item.error ? element('span', { class: 'attachment-progress' }, element('span', { class: 'spinner small' })) : null,
		element('button', { type: 'button', class: 'attachment-remove', 'aria-label': `Remove ${item.name}`, onclick: () => {
			chat.attachments = chat.attachments.filter(other => other !== item);
			renderAttachments(chat);
			renderComposer();
		} }, '×'))));
	parts.files.hidden = chat.attachments.length === 0;
}

// Attaches files: each uploads to the host right away, an image shows its thumbnail meanwhile, and the message waits for them.
function addAttachments(chat, files) {
	for (const file of files) {
		const item = { file, name: file.name || 'file', preview: null, path: null, error: '' };
		chat.attachments.push(item);
		if (imageType(item.name) || /^image\//.test(file.type)) {
			const reader = new FileReader();
			reader.addEventListener('load', () => {
				item.preview = typeof reader.result === 'string' && reader.result.startsWith('data:image/') ? reader.result : null;
				renderAttachments(chat);
			});
			reader.readAsDataURL(file);
		}
		item.upload = uploadFile(file).then(path => {
			item.path = path;
			// The sent prompt shows the image from what the page already holds, rather than reading it back from the host.
			if (item.preview) {
				state.files.set(path, item.preview);
			}
		}, error => {
			item.error = error.message;
		}).finally(() => renderAttachments(chat));
	}
	renderAttachments(chat);
	renderComposer();
}

const UPLOAD_CHUNK = 256 * 1024;

function encodeBase64(bytes) {
	let binary = '';
	for (let index = 0; index < bytes.length; index += 0x8000) {
		binary += String.fromCharCode(...bytes.subarray(index, index + 0x8000));
	}
	return btoa(binary);
}

// Uploads one file to the host in chunks under a name of its own and answers its path there, which the prompt mentions.
async function uploadFile(file) {
	const rpc = state.rpc;
	if (!rpc) {
		throw new RemoteError('closed', 'Not connected to the host.');
	}
	const name = newGuid() + '-' + (file.name || 'file');
	for (let offset = 0; ; offset += UPLOAD_CHUNK) {
		const bytes = new Uint8Array(await file.slice(offset, offset + UPLOAD_CHUNK).arrayBuffer());
		const final = offset + bytes.length >= file.size;
		const answer = await rpc.request('upload', { name, offset, data: encodeBase64(bytes), final });
		if (final) {
			if (typeof answer.path !== 'string') {
				throw new RemoteError('failed', 'The host did not say where it put the file.');
			}
			return answer.path;
		}
	}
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

async function submitComposer(chat, otherMode = false) {
	const parts = view.parts;
	const text = parts?.input.value ?? '';
	const attached = [...chat.attachments];
	if ((!text.trim() && attached.length === 0) || !state.rpc) {
		return;
	}
	// The message goes once its files are on the host.
	await Promise.all(attached.map(item => item.upload));
	const failed = attached.find(item => item.error);
	if (failed) {
		showBanner(`${failed.name} did not upload: ${failed.error}`, true);
		return;
	}
	const paths = attached.map(item => item.path);
	const clear = () => {
		chat.composer = '';
		chat.attachments = chat.attachments.filter(item => !attached.includes(item));
		parts.input.value = '';
		parts.resize();
		renderAttachments(chat);
		renderComposer();
	};
	const busy = Boolean(chat.session?.isBusy);
	view.stuck = true;
	try {
		if (text.trim() === '/clear' && !busy && paths.length === 0) {
			clear();
			await callChat(chat, 'Clear');
		} else if (busy) {
			// While the agent works, the message queues for after the turn or steers it, as the send mode says.
			if (await callChat(chat, 'Interject', [text, paths, state.steer !== otherMode]) !== false) {
				clear();
			} else {
				// The host's agent is still connecting; the message stays in the composer.
				showBanner('The agent is not ready for another message yet. Try again in a moment.', true);
			}
		} else {
			chat.lastSent = text;
			clear();
			await callChat(chat, 'Send', [text, paths]);
		}
	} catch (error) {
		restoreComposer(chat, text);
		reportFailure(error);
	}
}

// ---------- Start ----------

function watchScrolling() {
	const transcript = $('transcript');
	transcript.addEventListener('scroll', () => {
		view.stuck = isNearBottom(transcript);
		$('jump').classList.toggle('on', transcript.scrollHeight - transcript.scrollTop - transcript.clientHeight > 600);
	}, { passive: true });
	// The row the reader tapped, so what opens in it rises into place.
	transcript.addEventListener('click', event => view.tappedRow = event.target.closest?.('.row')?.dataset.key ?? null, true);
	// Files dropped on the prompt attach, as in Loom.
	const dock = $('dock');
	dock.addEventListener('dragover', event => {
		if (state.chat && view.parts && event.dataTransfer?.types.includes('Files')) {
			event.preventDefault();
		}
	});
	dock.addEventListener('drop', event => {
		if (state.chat && view.parts && event.dataTransfer?.files.length) {
			event.preventDefault();
			addAttachments(state.chat, [...event.dataTransfer.files]);
		}
	});
	// A keyboard, a question or a longer composer shrinks the transcript; the newest message stays in view when it was.
	new ResizeObserver(() => {
		if (view.stuck) {
			scrollToEnd();
		}
	}).observe(transcript);
	$('jump').addEventListener('click', () => transcript.scrollTo({ top: transcript.scrollHeight, behavior: canAnimate() ? 'smooth' : 'auto' }));
	// A tap on the chat's title goes back to the top, as the status bar does in a phone's own apps.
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
	$('host-chevron').innerHTML = icons.chevron;
	$('jump').innerHTML = icons.down;
	$('back').addEventListener('click', () => closeChat());
	$('notify').addEventListener('click', enablePush);
	// The account profile the sidebar shows; Loom keeps chats and projects per profile.
	$('profile').addEventListener('click', () => {
		const profiles = listProfiles();
		state.profile = profiles[(profiles.indexOf(currentProfile()) + 1) % profiles.length];
		localStorage.setItem(profileKey(state.hostId), state.profile);
		renderHeader();
		renderList();
	});
	document.documentElement.classList.toggle('standalone', navigator.standalone === true || window.matchMedia('(display-mode: standalone)').matches);
	wideLayout.addEventListener('change', () => render());
	setInterval(tickClocks, 250);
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
