import streamDeck from "@elgato/streamdeck";
import dgram from "node:dgram";
import os from "node:os";

const found = new Map(); // url -> { name, url, seen } from multicast beacons and the peers lists of reachable instances
let manual = []; // [{ name, url }] added by IP, kept in global settings

const seen = (url, name) => found.set(url, { name, url, seen: Date.now() });
const instances = () => {
	const live = [...found.values()].filter((p) => Date.now() - p.seen < 15000 && !manual.some((m) => m.url === p.url));
	return [...manual.map((m) => ({ ...m, manual: true })), ...live].sort((a, b) => a.name.localeCompare(b.name));
};

// Listen for the beacons every DisplayCast multicasts: "DisplayCast1|id|port|name" to 239.255.68.67:5368
const sock = dgram.createSocket({ type: "udp4", reuseAddr: true });
const join = () => Object.values(os.networkInterfaces()).flat().filter((a) => a.family === "IPv4" && !a.internal)
	.forEach((a) => { try { sock.addMembership("239.255.68.67", a.address); } catch {} }); // already joined
sock.on("message", (msg, from) => {
	const m = /^DisplayCast1\|[^|]+\|(\d+)\|(.*)$/s.exec(msg.toString());
	if (m) seen(`http://${from.address}:${m[1]}`, m[2]);
});
sock.on("error", (e) => streamDeck.logger.error(`Discovery: ${e.message}`));
sock.bind(5368, () => { join(); setInterval(join, 30000); }); // re-join so newly connected networks are picked up

/** Calls the DisplayCast REST API; every call returns the full state. */
async function api({ instance, password }, path = "state", method = "GET", body) {
	const auth = password ? { Authorization: "Basic " + Buffer.from(":" + password).toString("base64") } : {};
	const r = await fetch(`${instance}/api/${path}`, {
		method, body: body && JSON.stringify(body), signal: AbortSignal.timeout(3000), headers: { "Content-Type": "application/json", ...auth },
	});
	if (!r.ok) throw new Error(r.status === 401 ? "Wrong password" : `${r.status} ${r.statusText}`);
	const state = await r.json();
	state.peers.forEach((p) => seen(p.url, p.name)); // reach instances that multicast can't (other subnets)
	return state;
}

const screen = (s, st) => st.screens.find((x) => x.id === s.screen)?.state;
const kind = (action) => action.manifestId.split(".").pop();
const isOn = {
	screen: (s, st) => (s.screen === "*" ? st.screens.some((x) => x.state.visible) : !!screen(s, st)?.visible),
	source: (s, st) => (screen(s, st)?.sources[+s.slot || 0] ?? "") === (s.source ?? ""),
	preset: () => false,
};
const press = {
	screen: async (s) => {
		const show = s.mode === "show" || (s.mode !== "hide" && !isOn.screen(s, await api(s)));
		return api(s, (s.screen === "*" ? "" : `screens/${encodeURIComponent(s.screen)}/`) + (show ? "show" : "hide"), "POST");
	},
	source: async (s) => {
		const sources = [...(screen(s, await api(s))?.sources ?? [])];
		sources[+s.slot || 0] = s.source || null;
		return api(s, `screens/${encodeURIComponent(s.screen)}`, "PUT", { sources: Array.from(sources, (x) => x ?? null) });
	},
	preset: (s) => api(s, `presets/${encodeURIComponent(s.preset)}/apply`, "POST"),
};

const show = (action, s, st) => action.isKey() && kind(action) !== "preset" && action.setState(st && isOn[kind(action)](s, st) ? 1 : 0);

streamDeck.actions.onKeyDown(async ({ action, payload: { settings: s } }) => {
	try {
		if (!s.instance || (kind(action) !== "preset" && !s.screen)) throw new Error("Not configured");
		const st = await press[kind(action)](s);
		kind(action) === "preset" ? action.showOk() : show(action, s, st);
	} catch (e) {
		streamDeck.logger.warn(`${action.manifestId}: ${e.message}`);
		action.showAlert();
	}
});

// Keep key states in step with changes made elsewhere (web UI, other decks): one state read per instance every 2 s.
setInterval(async () => {
	const keys = await Promise.all([...streamDeck.actions].map(async (a) => [a, await a.getSettings()]));
	const states = new Map();
	for (const [a, s] of keys.filter(([, s]) => s.instance)) {
		if (!states.has(s.instance)) states.set(s.instance, api(s).catch(() => null));
		show(a, s, await states.get(s.instance));
	}
}, 2000);

/** Property inspector: lists instances, adds/removes ones by IP, and returns the selected instance's state. */
streamDeck.ui.onSendToPlugin(async ({ action, payload: { settings = {}, add, remove } }) => {
	const reply = {};
	try {
		if (add) {
			let a = add.trim();
			if (!a.includes("://")) a = "http://" + (/:\d+$/.test(a) ? a : a + ":8080");
			const url = new URL(a).origin;
			const st = await api({ ...settings, instance: url });
			manual = [...manual.filter((m) => m.url !== url), { name: st.name, url }];
			reply.added = url;
		}
		if (remove) manual = manual.filter((m) => m.url !== remove);
		if (add || remove) await streamDeck.settings.setGlobalSettings({ manual });
		const instance = reply.added ?? settings.instance;
		if (instance) reply.state = await api({ ...settings, instance });
	} catch (e) {
		reply[add ? "addError" : "error"] = `${add ? `Could not add ${add}` : "Could not reach it"}: ${e.message}`;
	}
	await streamDeck.ui.sendToPropertyInspector({ ...reply, instances: instances() });
});

streamDeck.connect().then(async () => (manual = (await streamDeck.settings.getGlobalSettings()).manual ?? []));
