cat > /dev/null
if grep -q rude "$AIFLOW_RESULT_FILE"; then
  echo "the answer is rude" >&2
  exit 1
fi
