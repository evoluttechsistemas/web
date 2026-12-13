// @ts-ignore
import { Encoder as EvanEncoder, Decoder as EvanDecoder, ctl } from '@evan/opus'
import { createRequire } from 'node:module'
const nodeRequire = createRequire(import.meta.url)

const OPUS_SAMPLE_RATE = 16000
const OPUS_CHANNELS = 1

const OPUS_CTL = {
	SET_BITRATE: 4002,
	SET_FORCE_MODE: 11002,
	SET_MAX_BANDWIDTH: 4004,
	SET_COMPLEXITY: 4010,
	SET_DTX: 4016,
	SET_SIGNAL: 4024,
	GET_FORCE_MODE: 11001,
	GET_PREDICTION_DISABLED: 4043,
	BANDWIDTH_WIDEBAND: 1103,
	FORCE_MODE_SILK_ONLY: 1000,
	SIGNAL_VOICE: 3001,
} as const

export type OpusEngine = 'evan' | 'discord'

export class OpusCodec {
	private encoder: any
	private decoder: any
	private readonly frameSize = 960
	private currentEngine: OpusEngine
	private decodeErrors = 0
	private decodeSuccess = 0
	private plcFrames = 0

	constructor(engine: OpusEngine = 'evan') {
		this.currentEngine = engine
		this.createEncoder(engine)
		this.createDecoder(engine)
		this.applySettings()
	}

	private createEncoder(engine: OpusEngine): void {
		if (engine === 'discord') {
			const { OpusEncoder } = nodeRequire('@discordjs/opus')
			this.encoder = new OpusEncoder(OPUS_SAMPLE_RATE, OPUS_CHANNELS)
			try { this.encoder.applyEncoderCTL(4000, 2048) } catch (e: any) {
				console.log(`[OpusCodec] discord: SET_APPLICATION failed (${e.message}), using default`)
			}
		} else {
			this.encoder = new EvanEncoder({
				sample_rate: OPUS_SAMPLE_RATE as any,
				channels: OPUS_CHANNELS as any,
				application: 'voip',
			})
		}
	}

	private createDecoder(engine: OpusEngine): void {
		if (engine === 'discord') {
			const { OpusEncoder } = nodeRequire('@discordjs/opus')
			this.decoder = new OpusEncoder(OPUS_SAMPLE_RATE, OPUS_CHANNELS)
		} else {
			this.decoder = new EvanDecoder({
				sample_rate: OPUS_SAMPLE_RATE as any,
				channels: OPUS_CHANNELS as any,
			})
		}
	}

	private setEncoderCTL(ctlId: number, value: number): boolean {
		try {
			if (this.currentEngine === 'discord') {
				this.encoder.applyEncoderCTL(ctlId, value)
			} else {
				this.encoder.ctl(ctlId, value)
			}
			return true
		} catch (e: any) {
			console.log(`[OpusCodec] CTL ${ctlId}=${value} FAILED: ${e.message || e}`)
			return false
		}
	}

	private applySettings(): void {
		if (this.currentEngine === 'discord') {
			this.encoder.setBitrate(24000)
		} else {
			this.encoder.ctl(ctl.set.bitrate, 24000)
		}

		this.setEncoderCTL(OPUS_CTL.SET_FORCE_MODE, OPUS_CTL.FORCE_MODE_SILK_ONLY)
		this.setEncoderCTL(OPUS_CTL.SET_MAX_BANDWIDTH, OPUS_CTL.BANDWIDTH_WIDEBAND)
		this.setEncoderCTL(OPUS_CTL.SET_COMPLEXITY, 6)
		this.setEncoderCTL(OPUS_CTL.SET_DTX, 1)
		this.setEncoderCTL(OPUS_CTL.SET_SIGNAL, OPUS_CTL.SIGNAL_VOICE)
	}

	encode(float32Audio: Float32Array): Buffer {
		const pcm16 = Buffer.alloc(float32Audio.length * 2)
		for (let i = 0; i < float32Audio.length; i++) {
			const sample = Math.max(-1.0, Math.min(1.0, float32Audio[i]!))
			const int16 = Math.round(sample * 32767)
			pcm16.writeInt16LE(int16, i * 2)
		}

		if (this.currentEngine === 'discord') {
			return this.encoder.encode(pcm16)
		}
		return Buffer.from(this.encoder.encode(pcm16))
	}

	decode(opusFrame: Buffer | null): Float32Array {
		let pcm16: Buffer

		if (opusFrame === null) {
			pcm16 = this.decodePLC()
			this.plcFrames++
		} else {
			try {
				if (this.currentEngine === 'discord') {
					pcm16 = this.decoder.decode(opusFrame)
				} else {
					pcm16 = Buffer.from(this.decoder.decode(opusFrame))
				}
				this.decodeSuccess++
			} catch {
				pcm16 = this.decodePLC()
				this.plcFrames++
				this.decodeErrors++
			}
		}

		const sampleCount = pcm16.length / 2
		const float32 = new Float32Array(sampleCount)
		for (let i = 0; i < sampleCount; i++) {
			const int16 = pcm16.readInt16LE(i * 2)
			float32[i] = int16 / 32768.0
		}

		return float32
	}

	private decodePLC(): Buffer {
		return Buffer.alloc(this.frameSize * 2)
	}

	getStats(): { success: number; errors: number; plc: number } {
		return {
			success: this.decodeSuccess,
			errors: this.decodeErrors,
			plc: this.plcFrames,
		}
	}

	getFrameSize(): number {
		return this.frameSize
	}

	getFrameDurationMs(): number {
		return (this.frameSize / OPUS_SAMPLE_RATE) * 1000
	}

	getSampleRate(): number {
		return OPUS_SAMPLE_RATE
	}

	dumpSettings(): void {
		const settings: Record<string, any> = {
			engine: this.currentEngine,
			frameSize: this.frameSize,
		}

		if (this.currentEngine === 'discord') {
			try { settings.bitrate = this.encoder.getBitrate() } catch { settings.bitrate = '?' }
			settings.note = 'discord engine — limited CTL readback'
		} else {
			try { settings.bitrate = this.encoder.ctl(ctl.get.bitrate) } catch { settings.bitrate = '?' }
			try { settings.complexity = this.encoder.ctl(ctl.get.complexity) } catch { settings.complexity = '?' }
			try { settings.signal = this.encoder.ctl(ctl.get.signal) } catch { settings.signal = '?' }
			try { settings.bandwidth = this.encoder.ctl(ctl.get.bandwidth) } catch { settings.bandwidth = '?' }
			try { settings.max_bandwidth = this.encoder.ctl(ctl.get.max_bandwidth) } catch { settings.max_bandwidth = '?' }
			try { settings.inband_fec = this.encoder.ctl(ctl.get.inband_fec) } catch { settings.inband_fec = '?' }
			try { settings.packet_loss_perc = this.encoder.ctl(ctl.get.packet_loss_perc) } catch { settings.packet_loss_perc = '?' }
			try { settings.dtx = this.encoder.ctl(ctl.get.dtx) } catch { settings.dtx = '?' }
			try { settings.vbr = this.encoder.ctl(ctl.get.vbr) } catch { settings.vbr = '?' }
			try { settings.force_mode = this.encoder.ctl(OPUS_CTL.GET_FORCE_MODE) } catch { settings.force_mode = 'unsupported' }
			try { settings.prediction_disabled = this.encoder.ctl(OPUS_CTL.GET_PREDICTION_DISABLED) } catch { settings.prediction_disabled = '?' }
		}
		console.log(`[OpusCodec] Settings:`, settings)
	}

	reset(): void {
		this.createEncoder(this.currentEngine)
		this.applySettings()
		this.decodeErrors = 0
		this.decodeSuccess = 0
		this.plcFrames = 0
	}

	destroy(): void {
		this.encoder = null
		this.decoder = null
	}
}
