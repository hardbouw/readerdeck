# ndk-build makefile (no CMake needed). PDFIUM_DIR is passed by Gradle and
# points at android/ThirdParty/pdfium-<variant>.
LOCAL_PATH := $(call my-dir)

include $(CLEAR_VARS)
LOCAL_MODULE := pdfium
LOCAL_SRC_FILES := $(PDFIUM_DIR)/lib/libpdfium.so
LOCAL_EXPORT_C_INCLUDES := $(PDFIUM_DIR)/include
include $(PREBUILT_SHARED_LIBRARY)

include $(CLEAR_VARS)
LOCAL_MODULE := readerdeck_jni
LOCAL_SRC_FILES := pdfium_jni.c
LOCAL_CFLAGS := -Wall -Werror -Wno-unused-parameter -std=c11
LOCAL_SHARED_LIBRARIES := pdfium
LOCAL_LDLIBS := -ljnigraphics -ldl -llog
include $(BUILD_SHARED_LIBRARY)
