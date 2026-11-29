export async function send(path, method, body) {
    const headers = { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' };
    if (body !== null) headers['Content-Type'] = 'application/json';
    const response = await fetch(path, { method, body, headers, credentials: 'same-origin', cache: 'no-store', redirect: 'error' });
    const content = await response.blob();
    return { status: response.status, body: content.size ? DotNet.createJSStreamReference(content) : null };
}
