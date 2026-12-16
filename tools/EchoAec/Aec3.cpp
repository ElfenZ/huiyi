#include "Aec3.h"

#include "api/audio/audio_processing.h"
#include "api/audio/echo_canceller3_config.h"
#include "modules/audio_processing/aec3/echo_canceller3.h"
#include "modules/audio_processing/audio_buffer.h"

namespace {
webrtc::EchoCanceller3Config LinearConfig() {
    webrtc::EchoCanceller3Config config;
    config.filter.export_linear_aec_output = true;
    return config;
}
}

struct EchoAec3 {
    const webrtc::StreamConfig stream{ECHO_AEC_RATE, 1};
    webrtc::AudioBuffer render{ECHO_AEC_RATE, 1, ECHO_AEC_RATE, 1, ECHO_AEC_RATE, 1};
    webrtc::AudioBuffer capture{ECHO_AEC_RATE, 1, ECHO_AEC_RATE, 1, ECHO_AEC_RATE, 1};
    webrtc::AudioBuffer linear{ECHO_AEC_RATE, 1, ECHO_AEC_RATE, 1, ECHO_AEC_RATE, 1};
    webrtc::EchoCanceller3 canceller{LinearConfig(), std::nullopt, ECHO_AEC_RATE, 1, 1};
};

EchoAec3* echo_aec3_create(void) {
    try {
        return new EchoAec3;
    } catch (...) {
        return nullptr;
    }
}

void echo_aec3_destroy(EchoAec3* aec) {
    delete aec;
}

int echo_aec3_process(EchoAec3* aec, const int16_t* render, const int16_t* mic, int16_t* clean) {
    try {
        aec->render.CopyFrom(render, aec->stream);
        aec->canceller.AnalyzeRender(&aec->render);
        aec->capture.CopyFrom(mic, aec->stream);
        aec->canceller.AnalyzeCapture(&aec->capture);
        // Mono 16 kHz uses one band with no resampler and the internal delay estimator.
        aec->canceller.ProcessCapture(&aec->capture, &aec->linear, false);
        aec->linear.CopyTo(aec->stream, clean);
        return 0;
    } catch (...) {
        return 1;
    }
}
