// Copyright (c) 2026 ktsu-dev contributors

namespace ktsu.EffectsHost.Plugin;

using ktsu.EffectsHost.Core;

using NPlug;

/// <summary>
/// The NPlug audio processor auto-built from an effect definition. Concrete effects subclass this
/// with their model type and class ids; all processing behaviour lives here.
/// </summary>
/// <typeparam name="TModel">The model type describing the effect's parameters.</typeparam>
/// <param name="tailSamples">
/// How long, in samples, the effect keeps producing output after its input goes silent: 0 (the
/// default) for none, or <see cref="uint.MaxValue"/> (VST3 <c>kInfiniteTail</c>) when the tail has
/// no fixed bound. Hosts use it to decide how long to keep processing after the input stops, and how
/// long an offline render runs. NPlug fixes it at construction, before the sample rate is known.
/// </param>
/// <remarks>
/// <see cref="ProcessMain"/> is the real-time sanctuary: it snapshots the model's normalized
/// parameter values into a preallocated buffer and hands the block to the <see cref="AudioEngine"/>.
/// Nothing on that path allocates, locks, or blocks.
/// </remarks>
public abstract class EffectsHostProcessor<TModel>(uint tailSamples = 0)
	: AudioProcessor<TModel>(AudioSampleSizeSupport.Float32, latencySamples: 0, tailSamples, AudioProcessContextRequirementFlags.None)
	where TModel : EffectsHostModel, new()
{
	private double[] hostNormalizedValues = [];
	private long engineRegistrationId;

	/// <summary>Gets the real-time engine, available once the processor has been initialized.</summary>
	public AudioEngine? Engine { get; private set; }

	/// <inheritdoc/>
	protected override bool Initialize(AudioHostApplication host)
	{
		AddAudioInput("Stereo Input", SpeakerArrangement.SpeakerStereo);
		AddAudioOutput("Stereo Output", SpeakerArrangement.SpeakerStereo);

		Engine = new AudioEngine(Model.Effect);
		hostNormalizedValues = new double[Model.EffectParameters.Count];
		engineRegistrationId = EngineRegistry.Register(Engine);
		return true;
	}

	/// <inheritdoc/>
	protected override void Terminate()
	{
		EngineRegistry.Unregister(engineRegistrationId);
		base.Terminate();
	}

	/// <inheritdoc/>
	protected override void OnConnect(IAudioConnectionPoint connectionPoint)
	{
		// Hand the controller a key to this processor's engine so the editor gets the direct
		// (in-process) UI→audio mailbox and the telemetry ring buffer.
		if (Host is { } host && host.TryCreateMessage(EngineRegistry.BridgeMessageId, out AudioMessage message))
		{
			using (message)
			{
				_ = message.Attributes.TrySetInt64(EngineRegistry.EngineIdAttribute, engineRegistrationId);
				connectionPoint?.Notify(message);
			}
		}
	}

	/// <inheritdoc/>
	protected override void OnActivate(bool isActive)
	{
		if (isActive)
		{
			Engine?.Prepare(new AudioEffectSetup(ProcessSetupData.SampleRate, ProcessSetupData.MaxSamplesPerBlock));
		}
		else
		{
			Engine?.Reset();
		}
	}

	/// <inheritdoc/>
	protected override void ProcessMain(in AudioProcessData data)
	{
		AudioEngine? currentEngine = Engine;
		if (currentEngine is null || data.Input.BusCount == 0 || data.Output.BusCount == 0 || data.SampleCount == 0)
		{
			return;
		}

		// Snapshot the host-synchronized normalized values. Reads are plain loads from the
		// model's shared parameter buffer; NPlug has already applied this block's inbound
		// parameter changes by the time ProcessMain runs.
		IReadOnlyList<EffectAudioParameter> parameters = Model.EffectParameters;
		for (int i = 0; i < hostNormalizedValues.Length; i++)
		{
			hostNormalizedValues[i] = parameters[i].NormalizedValue;
		}

		bool bypass = Model.ByPassParameter is { } byPassParameter && byPassParameter.NormalizedValue > 0.5;

		currentEngine.Process(
			hostNormalizedValues,
			bypass,
			ProcessSetupData.SampleRate,
			data.Input[0].GetChannelSpanAsFloat32(ProcessSetupData, data, 0),
			data.Input[0].GetChannelSpanAsFloat32(ProcessSetupData, data, 1),
			data.Output[0].GetChannelSpanAsFloat32(ProcessSetupData, data, 0),
			data.Output[0].GetChannelSpanAsFloat32(ProcessSetupData, data, 1));
	}
}
