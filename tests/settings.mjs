import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const web = new URL('../TVHeadEnd/Web/', import.meta.url);
const html = await readFile(new URL('tvheadend.html', web), 'utf8');
const script = await readFile(new URL('tvheadend.js', web), 'utf8');
const manifest = await readFile(new URL('../build.yaml', import.meta.url), 'utf8');
const plugin = await readFile(new URL('../TVHeadEnd/Plugin.cs', import.meta.url), 'utf8');
const pluginId = manifest.match(/^guid: "([a-f0-9-]+)"$/m)[1];
assert.ok(plugin.includes('new Guid("' + pluginId + '")'));
const { default: initialize } = await import('data:text/javascript;base64,' + Buffer.from(script).toString('base64'));
const fields = new Map(Array.from(html.matchAll(/id="([^"]+)"/g), ([, id]) => ['#' + id, {}]));
const handlers = {};
const view = {
    addEventListener(name, callback) {
        handlers[name] = callback;
    },
    querySelector(selector) {
        return selector === '.TVHclientConfigurationForm' ? view : fields.get(selector);
    }
};
let settings = { Priority: 0, IncludeUnnumberedChannels: false };
globalThis.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() {} };
globalThis.ApiClient = {
    async getPluginConfiguration(id) {
        assert.equal(id, pluginId);
        return { ...settings };
    },
    async updatePluginConfiguration(id, data) {
        assert.equal(id, pluginId);
        settings = data;
    }
};
initialize(view);
handlers.viewshow.call(view);
await Promise.resolve();
assert.match(html, /type="password" id="txtPassword"/);
assert.equal(Number(fields.get('#txtPriority').value), 0);
for (const name of ['FastChannelSwitching', 'EnableVideoCopy']) {
    assert.equal(fields.get('#chk' + name).checked, false);
    fields.get('#chk' + name).checked = true;
}
handlers.submit.call(view, { preventDefault() {} });
await Promise.resolve();
assert.equal(settings.EnableVideoCopy, true);
assert.equal(settings.FastChannelSwitching, true);
assert.equal(settings.IncludeUnnumberedChannels, false);
assert.equal(Number(settings.Priority), 0);
console.log('Settings defaults and save passed');
