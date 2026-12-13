import { randomBytes } from 'crypto'
import { hkdf } from 'baileys'
import type { SrtpKeyingMaterial } from './types.js'

export async function derivePerJidSrtpKey(callKey: Buffer, deviceJid: string): Promise<SrtpKeyingMaterial> {
	const output = await hkdf(callKey, 46, { info: deviceJid })
	return {
		masterKey: Buffer.from(output.subarray(0, 16)),
		masterSalt: Buffer.from(output.subarray(16, 30)),
	}
}

export function generateCallKey(): Buffer {
	return randomBytes(32)
}
