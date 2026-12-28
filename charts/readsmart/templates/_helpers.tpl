{{- define "readsmart.selectorLabels" -}}
app.kubernetes.io/name: readsmart
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "readsmart.labels" -}}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{ include "readsmart.selectorLabels" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}
