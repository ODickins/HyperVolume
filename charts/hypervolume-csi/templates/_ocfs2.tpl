{{/*
OCFS2 driver (ocfs2.hypervolume.io, plan 07) helpers. Separate from _helpers.tpl, whose defines are untouched: every
object of csi.hypervolume.io renders byte-identically with ocfs2.enabled true or false.
*/}}

{{- define "hypervolume-csi.ocfs2Image" -}}
{{- include "hypervolume-csi.image" (dict "image" .Values.ocfs2.image "defaultTag" .Chart.AppVersion) -}}
{{- end }}

{{/* The OCFS2 driver's host directory: its CSI socket and locks/ (the node-wide lock ocfs2-node). */}}
{{- define "hypervolume-csi.ocfs2PluginDir" -}}
{{- printf "%s/plugins/ocfs2.hypervolume.io" (include "hypervolume-csi.kubeletDir" .) -}}
{{- end }}

{{/* Labels of the OCFS2 objects: their own name, so no selector, PodMonitor or alert of the existing driver matches them. */}}
{{- define "hypervolume-csi.ocfs2Labels" -}}
app.kubernetes.io/name: hypervolume-ocfs2
app.kubernetes.io/part-of: hypervolume
app.kubernetes.io/component: {{ .component }}
{{ include "hypervolume-csi.helmLabels" .ctx }}
{{- end }}

{{/*
Checks of the OCFS2 values the schema can't express. Included once, from ocfs2-csidriver.yaml (only when enabled).
*/}}
{{- define "hypervolume-csi.validateOcfs2" -}}
{{- $o := .Values.ocfs2 }}
{{- $ports := dict }}
{{- $_ := set $ports "driver.httpPort" (int .Values.driver.httpPort) }}
{{- $_ := set $ports "node.provisioner.port" (int .Values.node.provisioner.port) }}
{{- $_ := set $ports "node.registrar.port" (int .Values.node.registrar.port) }}
{{- $_ := set $ports "node.livenessProbe.port" (int .Values.node.livenessProbe.port) }}
{{- $_ := set $ports "ocfs2.httpPort" (int $o.httpPort) }}
{{- $_ := set $ports "ocfs2.provisioner.httpPort" (int $o.provisioner.httpPort) }}
{{- $_ := set $ports "ocfs2.registrar.httpPort" (int $o.registrar.httpPort) }}
{{- $_ := set $ports "ocfs2.livenessProbe.port" (int $o.livenessProbe.port) }}
{{- $_ := set $ports "ocfs2.cluster.port" (int $o.cluster.port) }}
{{- $seen := dict }}
{{- range $name := keys $ports | sortAlpha }}
{{- $port := toString (get $ports $name) }}
{{- if hasKey $seen $port }}
{{- fail (printf "%s and %s are both %s: the OCFS2 pod is hostNetwork, so its ports are host ports and must differ from each other and from the existing node pod's ports." (get $seen $port) $name $port) }}
{{- end }}
{{- $_ := set $seen $port $name }}
{{- end }}
{{- if ge (int $o.shutdownTimeoutSeconds) (int $o.terminationGracePeriodSeconds) }}
{{- fail (printf "ocfs2.shutdownTimeoutSeconds (%d) must be below ocfs2.terminationGracePeriodSeconds (%d): the leave runs after the drain." (int $o.shutdownTimeoutSeconds) (int $o.terminationGracePeriodSeconds)) }}
{{- end }}
{{- if and $o.enforceHeadroom (lt (int .Values.driver.maxVolumesHeadroom) (add (int $o.maxVolumesPerNode) 1)) }}
{{- fail (printf "ocfs2.enforceHeadroom: driver.maxVolumesHeadroom (%d) must be at least ocfs2.maxVolumesPerNode + 1 (%d), so the xfs/ext4 driver never counts the OCFS2 disks' SCSI slots as free." (int .Values.driver.maxVolumesHeadroom) (add (int $o.maxVolumesPerNode) 1)) }}
{{- end }}
{{- if and $o.storageClass.enabled (has $o.storageClass.name (list .Values.storageClasses.xfs.name .Values.storageClasses.ext4.name)) }}
{{- fail "ocfs2.storageClass.name must differ from the xfs and ext4 StorageClass names." }}
{{- end }}
{{- if and $o.storageClass.enabled $o.storageClass.isDefault (or (and .Values.storageClasses.xfs.enabled .Values.storageClasses.xfs.isDefault) (and .Values.storageClasses.ext4.enabled .Values.storageClasses.ext4.isDefault)) }}
{{- fail "Only one StorageClass can be the default: ocfs2.storageClass.isDefault and an xfs/ext4 isDefault are both set." }}
{{- end }}
{{- end }}
