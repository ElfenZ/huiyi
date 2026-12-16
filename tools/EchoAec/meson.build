executable('EchoAec',
  'Main.cpp', 'Aec3.cpp',
  dependencies: [audio_processing_dep, os_deps],
  include_directories: webrtc_inc,
  cpp_args: platform_cflags + ['-DWIN32_LEAN_AND_MEAN', '-DWEBRTC_APM_DEBUG_DUMP=0'],
  link_args: ['/Brepro'],
  install: false,
)
