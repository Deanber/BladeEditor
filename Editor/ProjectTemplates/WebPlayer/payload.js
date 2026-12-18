// Inline ciphertext works from local files without a fetch or a module server.
globalThis.bladeReadPayload = async element => {
  if (!globalThis.crypto?.subtle)
    throw Error("Encrypted Player data requires HTTPS, localhost or a trusted local file.");
  const decode = value => {
    const text = atob(value), bytes = new Uint8Array(text.length);
    for (let i = 0; i < bytes.length; ++i) bytes[i] = text.charCodeAt(i);
    return bytes;
  };
  const key = await crypto.subtle.importKey("raw", decode(element.dataset.key), "AES-GCM", false, ["decrypt"]);
  const data = decode(element.textContent);
  const compressed = await crypto.subtle.decrypt({
    name: "AES-GCM", iv: data.subarray(0, 12), additionalData: new TextEncoder().encode(element.id)
  }, key, data.subarray(12));
  const stream = new Blob([compressed]).stream().pipeThrough(new DecompressionStream("gzip"));
  return new Response(stream).json();
};
