# The FilmSense SDK's C++ examples, for any platform with CMake (Windows: build.cmd needs no CMake).
#   cmake -S . -B build && cmake --build build --config Release
# The programs are built into build/ (build/Release with Visual Studio) next to a copy of the FilmSense library for
# this platform (../../bin/<platform>) and the sample data.
cmake_minimum_required(VERSION 3.16)
project(FilmSenseExamples CXX)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(SDK ${CMAKE_CURRENT_SOURCE_DIR}/../..)
if(WIN32)
  if(CMAKE_SIZEOF_VOID_P EQUAL 4)
    set(RID win-x86)
  elseif(CMAKE_SYSTEM_PROCESSOR MATCHES "ARM64|arm64")
    set(RID win-arm64)
  else()
    set(RID win-x64)
  endif()
  set(FS_LIB ${SDK}/bin/${RID}/filmsense.lib)
elseif(APPLE)
  if(CMAKE_SYSTEM_PROCESSOR MATCHES "arm64")
    set(RID osx-arm64)
  else()
    set(RID osx-x64)
  endif()
  set(FS_LIB ${SDK}/bin/${RID}/libfilmsense.dylib)
else()
  set(RID linux-x64)
  set(FS_LIB ${SDK}/bin/${RID}/libfilmsense.so)
endif()

foreach(example 01-Analysis/analysis 02-Measurement/measurement 03-QuickFit/quickfit 04-AiBatchToCsv/aibatch 05-Simulation/simulation)
  get_filename_component(name ${example} NAME)
  add_executable(${name} ${example}.cpp)
  target_include_directories(${name} PRIVATE ${SDK}/include)
  target_link_libraries(${name} PRIVATE ${FS_LIB})
  if(APPLE)
    set_target_properties(${name} PROPERTIES BUILD_RPATH "@executable_path")   # libfilmsense.dylib beside the program
  endif()
  # the library and what it needs (layers, AI models, network runtime), and the sample data, beside the programs
  # (the AI folder is replaced, not merged: nothing an older build left behind stays)
  add_custom_command(TARGET ${name} POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E remove_directory $<TARGET_FILE_DIR:${name}>/Assets
    COMMAND ${CMAKE_COMMAND} -E copy_directory ${SDK}/bin/${RID} $<TARGET_FILE_DIR:${name}>
    COMMAND ${CMAKE_COMMAND} -E copy_directory ${SDK}/src/data $<TARGET_FILE_DIR:${name}>/data)
endforeach()
