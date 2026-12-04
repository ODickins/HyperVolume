{{/*
Labels every object gets on top of the plain manifests' own: Helm's bookkeeping labels. Pod templates and selectors
don't get them (selectors are immutable and must match deploy/kubernetes, so a plain-YAML install can move to Helm).
*/}}
{{- define "hypervolume-csi.helmLabels" -}}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/instance: {{ .Release.Name | trunc 63 | trimSuffix "-" }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
{{- end }}

{{/* Labels of objects in the plain manifests that only carry part-of. */}}
{{- define "hypervolume-csi.labels" -}}
app.kubernetes.io/part-of: hypervolume
{{ include "hypervolume-csi.helmLabels" . }}
{{- end }}

{{/* Labels of a component's objects (ServiceAccount, RBAC). Argument: (dict "ctx" $ "component" "node"). */}}
{{- define "hypervolume-csi.componentLabels" -}}
app.kubernetes.io/part-of: hypervolume
app.kubernetes.io/component: {{ .component }}
{{ include "hypervolume-csi.helmLabels" .ctx }}
{{- end }}

{{/*
An image reference from {registry, repository, tag, digest}: <registry>/<repository>:<tag>[@<digest>].
Argument: (dict "image" .Values.image "defaultTag" "x").
*/}}
{{- define "hypervolume-csi.image" -}}
{{- $image := .image -}}
{{- $name := $image.repository -}}
{{- if $image.registry }}{{ $name = printf "%s/%s" (trimSuffix "/" $image.registry) $image.repository }}{{ end -}}
{{- $tag := $image.tag | default .defaultTag -}}
{{- if $tag }}{{ $name = printf "%s:%s" $name $tag }}{{ end -}}
{{- if $image.digest }}{{ $name = printf "%s@%s" $name $image.digest }}{{ end -}}
{{- $name -}}
{{- end }}

{{- define "hypervolume-csi.driverImage" -}}
{{- include "hypervolume-csi.image" (dict "image" .Values.image "defaultTag" .Chart.AppVersion) -}}
{{- end }}

{{/* Host paths derived from kubeletDir. */}}
{{- define "hypervolume-csi.kubeletDir" -}}
{{- .Values.kubeletDir | trimSuffix "/" -}}
{{- end }}

{{- define "hypervolume-csi.pluginDir" -}}
{{- .Values.pluginDir | default (printf "%s/plugins/csi.hypervolume.io" (include "hypervolume-csi.kubeletDir" .)) | trimSuffix "/" -}}
{{- end }}

{{- define "hypervolume-csi.registrationDir" -}}
{{- .Values.registrationDir | default (printf "%s/plugins_registry" (include "hypervolume-csi.kubeletDir" .)) | trimSuffix "/" -}}
{{- end }}

{{/* "true" when the plugin directory is below kubeletDir (the driver then sees it through the kubelet-dir mount). */}}
{{- define "hypervolume-csi.pluginDirUnderKubeletDir" -}}
{{- if hasPrefix (printf "%s/" (include "hypervolume-csi.kubeletDir" .)) (printf "%s/" (include "hypervolume-csi.pluginDir" .)) }}true{{ end -}}
{{- end }}

{{/* The driver's key file in the container. */}}
{{- define "hypervolume-csi.keyFile" -}}
/etc/hypervolume/auth/{{ .Values.auth.secretKey }}
{{- end }}

{{/*
Checks the schema can't express. Fails the render with a message that says what to do. Included once, from
csidriver.yaml.
*/}}
{{- define "hypervolume-csi.validate" -}}
{{- range $name, $value := .Values.auth }}
{{- if not (has $name (list "existingSecret" "secretKey")) }}
{{- fail (printf "auth.%s is not supported: this chart never takes the pool key as a value (it would land in the release history, the shell history and every values file). Create the Secret from the agent's `auth show-key` through a file (see NOTES.txt or docs/reference/runbook.md, Install step 2) and name it with auth.existingSecret (default hypervolume-auth)." $name) }}
{{- end }}
{{- end }}
{{- if not .Values.auth.existingSecret }}
{{- fail "auth.existingSecret must name the Secret that holds the pool key (default hypervolume-auth)." }}
{{- end }}
{{- $shutdown := int .Values.driver.shutdownTimeoutSeconds }}
{{- $grace := int .Values.node.terminationGracePeriodSeconds }}
{{- if ge $shutdown $grace }}
{{- fail (printf "driver.shutdownTimeoutSeconds (%d) must be below node.terminationGracePeriodSeconds (%d): the driver needs time to exit before the kubelet kills it." $shutdown $grace) }}
{{- end }}
{{- $nodePorts := dict }}
{{- $_ := set $nodePorts "driver.httpPort" (int .Values.driver.httpPort) }}
{{- $_ := set $nodePorts "node.provisioner.port" (int .Values.node.provisioner.port) }}
{{- $_ := set $nodePorts "node.registrar.port" (int .Values.node.registrar.port) }}
{{- $_ := set $nodePorts "node.livenessProbe.port" (int .Values.node.livenessProbe.port) }}
{{- $seen := dict }}
{{- range $name := keys $nodePorts | sortAlpha }}
{{- $port := toString (get $nodePorts $name) }}
{{- if hasKey $seen $port }}
{{- fail (printf "%s and %s are both %s: the node pod's ports must differ (with node.hostNetwork they are host ports too)." (get $seen $port) $name $port) }}
{{- end }}
{{- $_ := set $seen $port $name }}
{{- end }}
{{- if and .Values.resizer.enabled (eq (int .Values.driver.httpPort) (int .Values.resizer.externalResizer.port)) }}
{{- fail (printf "driver.httpPort and resizer.externalResizer.port are both %d: the resizer pod's ports must differ." (int .Values.driver.httpPort)) }}
{{- end }}
{{- if and .Values.resizer.enabled (gt (int .Values.resizer.replicas) 1) (not .Values.resizer.externalResizer.leaderElection) }}
{{- fail "resizer.replicas > 1 needs resizer.externalResizer.leaderElection: true (two active resizers would race on the same PVCs)." }}
{{- end }}
{{- if and .Values.storageClasses.xfs.enabled .Values.storageClasses.ext4.enabled (eq .Values.storageClasses.xfs.name .Values.storageClasses.ext4.name) }}
{{- fail "storageClasses.xfs.name and storageClasses.ext4.name must differ." }}
{{- end }}
{{- if and .Values.storageClasses.xfs.enabled .Values.storageClasses.ext4.enabled .Values.storageClasses.xfs.isDefault .Values.storageClasses.ext4.isDefault }}
{{- fail "Only one StorageClass can be the default: set isDefault on xfs or ext4, not both." }}
{{- end }}
{{- end }}
