// In-memory WebView2 transport for settings UI tests. No native host is loaded.
const mockHost = new EventTarget();
const snapshots = {
  MouseEnhanceSettings: {},
  FindMouseSettings: {},
  CursorWrapSettings: {},
};
window.chrome.webview = mockHost;
mockHost.failLoad = true;
mockHost.failSave = true;
mockHost.postMessage = function (json) {
  const call = JSON.parse(json);
  if (call.type === 'appReady') return;
  const reply = { type: 'methodResult', messageId: call.messageId, success: true };
  const state = snapshots[call.serviceName];
  if (call.type === 'GetService') {
    reply.result = { lifetime: 'Singleton', properties: [] };
  } else if (call.type === 'CallMethod') {
    switch (call.methodName) {
      case 'Load':
        if (this.failLoad && call.serviceName === 'MouseEnhanceSettings') {
          this.failLoad = false;
          reply.success = false;
          reply.error = '无法读取模拟设置，请重新读取。';
        }
        break;
      case 'Save':
        if (this.failSave) {
          this.failSave = false;
          reply.success = false;
          reply.error = '模拟宿主暂时无法写入。'.repeat(22) + '请重试。';
        } else {
          const [field, jsonValue] = call.parameters;
          state[field] = JSON.parse(jsonValue);
        }
        break;
      default:
        throw new Error('未模拟的方法 ' + call.methodName);
    }
    reply.result = state;
  }
  setTimeout(() => this.dispatchEvent(new MessageEvent('message', {
    data: JSON.stringify(reply),
  })), call.methodName === 'Save' ? 500 : 0);
};
